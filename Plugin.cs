using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

// split into multiple cs files because ocd
// add new custom mneu support
//add mod blacklist option 
// improve search function to be less jittery
// possibly add a way to distinguish between internal and external? probably not thow 
// add custom saved loadout options 

namespace UnrestrictedWeapons
{
    [BepInPlugin("com.nikkorap.justj.UnrestrictedWeapons_1.6.0", "Unrestricted Weapons", "1.6.0")]
    public class Plugin : BaseUnityPlugin
    {
        public static Plugin Instance { get; private set; }
        internal static new ManualLogSource Logger;
        private static Harmony _harmony;
        private static readonly AccessTools.FieldRef<WeaponSelector, TMP_Dropdown> WeaponSelectorDropdownRef =
            AccessTools.FieldRefAccess<WeaponSelector, TMP_Dropdown>("dropdown");
        private static readonly AccessTools.FieldRef<WeaponSelector, TextMeshProUGUI> WeaponSelectorDropdownTextRef =
            AccessTools.FieldRefAccess<WeaponSelector, TextMeshProUGUI>("dropdownText");

        private bool cached = false;
        public List<WeaponMount> originalMounts = new List<WeaponMount>();
        private readonly Dictionary<WeaponMount, string> _mountKey = new Dictionary<WeaponMount, string>();
        private List<string> _filterTokens = new List<string>();
        private bool _blueprinterRefreshDone;

        private ConfigEntry<bool> ModEnabled;
        private ConfigEntry<bool> BlockAI;
        private ConfigEntry<bool> ToggleWhitelist;
        private ConfigEntry<string> BlacklistCsv;

        private void Awake()
        {
            Instance = this;
            this.hideFlags = HideFlags.HideAndDontSave;
            Logger = base.Logger;
            ModEnabled = Config.Bind("General", "ModEnabled", true, "Enable the mod");
            BlockAI = Config.Bind("General", "BlockAI", true, "force AI to use normal loadouts");
            ModEnabled.SettingChanged += (_, __) => ToggleMod(ModEnabled.Value);

            ToggleWhitelist = Config.Bind("General", "ToggleWhitelist", false, "Use the blacklist as a whitelist instead");
            BlacklistCsv = Config.Bind("General", "Part Blacklist (comma-separated)", "flare, afv, lcv, hlt, container, hook, flex, Turret, 750", "Lowercase substrings to block mounts");
            BlacklistCsv.SettingChanged += (_, __) =>
            {
                UpdateFilterTokens();
                if (cached && ModEnabled.Value) { ToggleMod(false); ToggleMod(true); }
            };

            ToggleWhitelist.SettingChanged += (_, __) =>
            {
                Logger.LogInfo($"Filter mode set to {(ToggleWhitelist.Value ? "Whitelist" : "Blacklist")}");
                if (cached && ModEnabled.Value) { ToggleMod(false); ToggleMod(true); }
            };


            UpdateFilterTokens();
            _harmony = new Harmony("com.nikkorap.UnrestrictedWeapons_1.6.0");
            _harmony.PatchAll();
            InstallBlueprinterCompletionHook();
        }

        private void InstallBlueprinterCompletionHook()
        {
            Type blueprinterPluginType = AccessTools.TypeByName("Blueprinter.Plugin");
            MethodInfo runRoutine = blueprinterPluginType == null ? null : AccessTools.Method(blueprinterPluginType, "RunRoutine");
            MethodInfo completion = runRoutine == null ? null : AccessTools.EnumeratorMoveNext(runRoutine);

            if (completion == null)
            {
                Logger.LogWarning("Blueprinter completion hook unavailable; modded mounts will not receive the one-time refresh.");
                return;
            }

            _harmony.Patch(completion, postfix: new HarmonyMethod(typeof(Plugin), nameof(BlueprinterRunRoutinePostfix)));
            Logger.LogInfo("Waiting for Blueprinter bundle loading to complete before the final weapon-mount refresh.");
        }

        private static void BlueprinterRunRoutinePostfix(bool __result)
        {
            if (__result || Instance == null || Instance._blueprinterRefreshDone) return;

            Instance._blueprinterRefreshDone = true;
            Instance.RefreshWeaponMountCache();
            Logger.LogInfo("Blueprinter finished loading; refreshed the weapon-mount cache once.");
        }

        private void UpdateFilterTokens()
        {
            string raw = BlacklistCsv?.Value ?? string.Empty;
            _filterTokens = raw
                .Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim().ToLowerInvariant())
                .Where(t => t.Length > 0)
                .Distinct().ToList();

            Logger.LogInfo($"Filter tokens: [{string.Join(", ", _filterTokens)}] (mode={(ToggleWhitelist.Value ? "whitelist" : "blacklist")})");
        }

        private bool IsAllowed(WeaponMount wm)
        {
            if (wm == null) return false;
            if (_filterTokens.Count == 0) return !ToggleWhitelist.Value;

            if (!_mountKey.TryGetValue(wm, out string key) || key == null)
                key = ((wm.mountName ?? wm.name) ?? string.Empty).ToLowerInvariant();

            bool matches = _filterTokens.Any(tok => key.Contains(tok));
            return ToggleWhitelist.Value ? matches : !matches;
        }


        // blueprinter fix for weapons after Encyclopedia.AfterLoad keep this for now as working
        private void RefreshWeaponMountCache()
        {
            List<WeaponMount> mounts = Resources.FindObjectsOfTypeAll<WeaponMount>()
                .Where(m => m != null)
                .ToList();

            if (mounts.Count == 0)
            {
                Logger.LogWarning("No WeaponMounts found; skipping refresh.");
                return;
            }

            int added = 0;
            foreach (WeaponMount m in mounts)
            {
                if (_mountKey.ContainsKey(m)) continue;

                string key = ((m.mountName ?? m.name) ?? string.Empty).ToLowerInvariant();
                _mountKey[m] = key;
                if (m.mountName is string s && !s.Contains(" [")) m.mountName = $"{s} [{m.name}]";
                originalMounts.Add(m);
                added++;
            }

            bool wasCached = cached;
            cached = originalMounts.Count > 0;
            if (!wasCached && cached) ToggleMod(ModEnabled.Value);

            if (added > 0)
                Logger.LogInfo($"Weapon mount cache refreshed: added {added}, total {originalMounts.Count}.");
        }

        private void ToggleMod(bool enable)
        {
            if (!cached) return;

            Logger.LogInfo($"ToggleMod {(enable ? "Enabled" : "Disabled")} on mounts={originalMounts.Count}. mode={(ToggleWhitelist.Value ? "whitelist" : "blacklist")}");
        }

        private static void EnsureWeaponSearchController(WeaponSelector selector)
        {
            if (selector == null) return;

            TMP_Dropdown dropdown = WeaponSelectorDropdownRef(selector);
            if (dropdown == null) return;

            TextMeshProUGUI dropdownText = WeaponSelectorDropdownTextRef(selector);
            WeaponDropdownSearchController controller = selector.GetComponent<WeaponDropdownSearchController>();
            if (controller == null)
            {
                controller = selector.gameObject.AddComponent<WeaponDropdownSearchController>();
            }

            controller.Configure(selector, dropdown, dropdownText);
        }

        public class PatchState
        {
            public HardpointSet Set;
            public List<WeaponMount> OriginalOptions;
        }

        [HarmonyPatch(typeof(WeaponSelector), "Awake")]
        static class WeaponSelectorAwakePatch
        {
            static void Postfix(WeaponSelector __instance)
            {
                EnsureWeaponSearchController(__instance);
            }
        }

        [HarmonyPatch(typeof(WeaponSelector), "Initialize", new Type[] { typeof(HardpointSet), typeof(NuclearOption.SavedMission.SavedLoadout.SelectedMount?) })]
        static class WeaponSelectorInitializePatch
        {
            static void Postfix(WeaponSelector __instance)
            {
                EnsureWeaponSearchController(__instance);
            }
        }

        [HarmonyPatch(typeof(WeaponSelector), "Initialize", new Type[] { typeof(Aircraft), typeof(HardpointSet), typeof(FactionHQ), typeof(Airbase) })]
        static class WeaponSelectorInitializeAirbasePatch
        {
            static void Postfix(WeaponSelector __instance)
            {
                EnsureWeaponSearchController(__instance);
            }
        }

        [HarmonyPatch(typeof(WeaponSelector), "DropdownChanged")]
        static class WeaponSelectorDropdownChangedPatch
        {
            static bool Prefix(WeaponSelector __instance, ref int index)
            {
                WeaponDropdownSearchController controller = __instance == null
                    ? null
                    : __instance.GetComponent<WeaponDropdownSearchController>();
                return controller == null || controller.TryRemapSelection(ref index);
            }
        }

        [HarmonyPatch(typeof(WeaponChecker), "GetAvailableWeaponsNonAlloc")]
        static class GetAvailableWeaponsNonAlloc_FeedOriginal
        {
            static void Prefix(System.Reflection.MethodBase __originalMethod, object[] __args, out PatchState __state)
            {
                __state = null;

                if (Instance == null || !Instance.ModEnabled.Value) return;


                HardpointSet hardpointSet = null;

                if (__args != null)
                {
                    for (int i = 0; i < __args.Length; i++)
                    {
                        if (__args[i] is HardpointSet hs)
                        {
                            hardpointSet = hs;
                            break;
                        }
                    }
                }

                if (hardpointSet == null) return;

                bool isUI = false;
                var trace = new System.Diagnostics.StackTrace();
                foreach (var frame in trace.GetFrames())
                {
                    var m = frame.GetMethod();
                    if (m != null && m.DeclaringType != null)
                    {
                        if (m.DeclaringType.Name.Contains("WeaponSelector"))
                        {
                            isUI = true;
                            break;
                        }
                    }
                }

                if (isUI || !Instance.BlockAI.Value)
                {
                    List<WeaponMount> original = hardpointSet.weaponOptions;
                    List<WeaponMount> expanded = new List<WeaponMount>(original);
                    HashSet<int> seen = new HashSet<int>(original.Where(x => x != null).Select(x => x.GetInstanceID()));

                    foreach (WeaponMount wm in Instance.originalMounts)
                    {
                        if (wm != null && Instance.IsAllowed(wm) && seen.Add(wm.GetInstanceID()))
                            expanded.Add(wm);
                    }

                    __state = new PatchState { Set = hardpointSet, OriginalOptions = original };
                    hardpointSet.weaponOptions = expanded;
                }
            }

            static void Postfix(PatchState __state)
            {
                if (__state != null && __state.Set != null && __state.OriginalOptions != null)
                {
                    __state.Set.weaponOptions = __state.OriginalOptions;
                }
            }
        }

        [HarmonyPatch(typeof(WeaponChecker), "VetLoadout")]
        static class VetLoadout_FeedOriginal
        {
            static void Prefix(AircraftDefinition definition, NuclearOption.Networking.Player player, out List<PatchState> __state)
            {
                __state = null;
                if (Instance == null || !Instance.ModEnabled.Value) return;


                if (definition == null || definition.unitPrefab == null) return;
                
                Aircraft aircraft = definition.unitPrefab.GetComponent<Aircraft>();
                if (aircraft == null || aircraft.weaponManager == null || aircraft.weaponManager.hardpointSets == null) return;

                bool allow = (player != null) || !Instance.BlockAI.Value;

                if (!allow) return;

                __state = new List<PatchState>();

                foreach (HardpointSet hs in aircraft.weaponManager.hardpointSets)
                {
                    if (hs == null) continue;

                    List<WeaponMount> original = hs.weaponOptions;
                    List<WeaponMount> expanded = new List<WeaponMount>(original);
                    HashSet<int> seen = new HashSet<int>(original.Where(x => x != null).Select(x => x.GetInstanceID()));

                    foreach (WeaponMount wm in Instance.originalMounts)
                    {
                        if (wm != null && Instance.IsAllowed(wm) && seen.Add(wm.GetInstanceID()))
                            expanded.Add(wm);
                    }

                    __state.Add(new PatchState { Set = hs, OriginalOptions = original });
                    hs.weaponOptions = expanded;
                }
            }

            static void Postfix(List<PatchState> __state)
            {
                if (__state != null)
                {
                    foreach (PatchState state in __state)
                    {
                        if (state != null && state.Set != null && state.OriginalOptions != null)
                        {
                            state.Set.weaponOptions = state.OriginalOptions;
                        }
                    }
                }
            }
        }

        [HarmonyPatch(typeof(Encyclopedia), "AfterLoad", new Type[] { })]
        public static class EncyclopediaAfterLoadPatch
        {
            static void Postfix() => Instance.RefreshWeaponMountCache();
        }
    }

    public class WeaponDropdownSearchController : MonoBehaviour
    {
        private const float SearchBarHeight = 30f;
        private const float SearchBarMargin = 8f;

        private static readonly BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo DropdownInstanceField = typeof(TMP_Dropdown).GetField("m_Dropdown", InstanceFlags);

        private TMP_Dropdown _dropdown;
        private TextMeshProUGUI _styleSource;
        private GameObject _activeDropdownRoot;
        private GameObject _searchOverlayRoot;
        private TMP_InputField _searchField;
        private RectTransform _viewportRect;
        private readonly List<DropdownItemEntry> _items = new List<DropdownItemEntry>();
        // Persists across dropdown close/open so picking an item doesn't wipe the search.
        private string _searchText = string.Empty;
        private bool _focusedThisOpen;
        private WeaponSelector _selector;
        // Keyboard maps disabled while the search field has focus, so typing a search
        // doesn't fire game keybinds. Restored as soon as focus leaves the field.
        private readonly List<ControllerMap> _disabledKeyboardMaps = new List<ControllerMap>();
        private bool _keysSuppressed;
        // ScrollRect sensitivity captured before first change; scaled up for long lists below.
        private float _baseScrollSensitivity = -1f;

        public void Configure(WeaponSelector selector, TMP_Dropdown dropdown, TextMeshProUGUI styleSource)
        {
            _selector = selector;
            _dropdown = dropdown;
            _styleSource = styleSource;
        }

        private void OnDestroy()
        {
            RestoreKeys();
        }

        private void SyncKeySuppression()
        {
            bool focused = _searchField != null && _searchField.isFocused;
            if (focused && !_keysSuppressed)
            {
                SuppressKeys();
            }
            else if (!focused && _keysSuppressed)
            {
                RestoreKeys();
            }
        }

        private void SuppressKeys()
        {
            var player = GameManager.playerInput;
            if (player == null || player.controllers == null || player.controllers.maps == null)
            {
                return;
            }

            var maps = new List<ControllerMap>();
            player.controllers.maps.GetAllMaps(ControllerType.Keyboard, maps);
            _disabledKeyboardMaps.Clear();
            foreach (ControllerMap map in maps)
            {
                if (map != null && map.enabled)
                {
                    map.enabled = false;
                    _disabledKeyboardMaps.Add(map);
                }
            }

            _keysSuppressed = true;
        }

        private void RestoreKeys()
        {
            foreach (ControllerMap map in _disabledKeyboardMaps)
            {
                if (map != null)
                {
                    map.enabled = true;
                }
            }

            _disabledKeyboardMaps.Clear();
            _keysSuppressed = false;
        }

        private void Update()
        {
            if (_dropdown == null || DropdownInstanceField == null)
            {
                return;
            }

            GameObject liveDropdown = DropdownInstanceField.GetValue(_dropdown) as GameObject;
            if (liveDropdown != null && !liveDropdown.activeInHierarchy)
            {
                liveDropdown = null;
            }

            if (liveDropdown != _activeDropdownRoot)
            {
                HandleDropdownRootChanged(liveDropdown);
            }

            SyncKeySuppression();

            if (_activeDropdownRoot == null)
            {
                return;
            }

            if (_searchField == null)
            {
                BuildSearchField(_activeDropdownRoot);
                CacheDropdownItems(_activeDropdownRoot);
                // Always: reapplies a preserved search, and tunes scroll speed for the full list.
                ApplyFilter();
            }
            else
            {
                UpdateOverlayPlacement(_activeDropdownRoot);
            }
        }

        private void HandleDropdownRootChanged(GameObject newRoot)
        {
            _activeDropdownRoot = newRoot;
            _searchField = null;
            _viewportRect = null;
            _items.Clear();
            _focusedThisOpen = false;

            if (_searchOverlayRoot != null)
            {
                Destroy(_searchOverlayRoot);
                _searchOverlayRoot = null;
            }
            // _searchText intentionally kept: reapplied on next open.
        }

        private void BuildSearchField(GameObject dropdownRoot)
        {
            RectTransform rootRect = dropdownRoot.transform as RectTransform;
            if (rootRect == null)
            {
                return;
            }

            RectTransform viewport = dropdownRoot.transform.Find("Viewport") as RectTransform;
            _viewportRect = viewport;
            if (_viewportRect == null || _viewportRect.Find("Content") == null)
            {
                return;
            }

            if (_searchOverlayRoot == null)
            {
                _searchOverlayRoot = new GameObject("WeaponSearchOverlay", typeof(RectTransform), typeof(Image), typeof(TMP_InputField));
                _searchOverlayRoot.transform.SetParent(dropdownRoot.transform, false);
                _searchOverlayRoot.transform.SetAsLastSibling();

                RectTransform searchRect = _searchOverlayRoot.GetComponent<RectTransform>();
                searchRect.anchorMin = new Vector2(0f, 1f);
                searchRect.anchorMax = new Vector2(1f, 1f);
                searchRect.pivot = new Vector2(0.5f, 0f);

                Image background = _searchOverlayRoot.GetComponent<Image>();
                background.color = new Color(0f, 0f, 0f, 0.95f);
                background.raycastTarget = true;

                GameObject textArea = new GameObject("Text Area", typeof(RectTransform));
                textArea.transform.SetParent(_searchOverlayRoot.transform, false);
                RectTransform textAreaRect = textArea.GetComponent<RectTransform>();
                textAreaRect.anchorMin = Vector2.zero;
                textAreaRect.anchorMax = Vector2.one;
                textAreaRect.offsetMin = new Vector2(8f, 4f);
                textAreaRect.offsetMax = new Vector2(-8f, -4f);

                TextMeshProUGUI textComponent = CreateTextElement("Text", textArea.transform, string.Empty, new Color(0.85f, 1f, 0.85f, 1f));
                textComponent.alignment = TextAlignmentOptions.Left;

                TextMeshProUGUI placeholderComponent = CreateTextElement("Placeholder", textArea.transform, "Search", new Color(0.65f, 0.8f, 0.65f, 0.65f));
                placeholderComponent.fontStyle = FontStyles.Italic;
                placeholderComponent.alignment = TextAlignmentOptions.Left;

                _searchField = _searchOverlayRoot.GetComponent<TMP_InputField>();
                _searchField.textViewport = textAreaRect;
                _searchField.textComponent = textComponent;
                _searchField.placeholder = placeholderComponent;
                _searchField.lineType = TMP_InputField.LineType.SingleLine;
                _searchField.interactable = true;
                _searchField.enabled = true;
                _searchField.targetGraphic = background;
                _searchField.customCaretColor = true;
                _searchField.caretColor = new Color(0.85f, 1f, 0.85f, 1f);
                _searchField.caretWidth = 2;
                _searchField.caretBlinkRate = 0.85f;
                _searchField.onValueChanged.AddListener(OnSearchValueChanged);
            }
            else
            {
                _searchOverlayRoot.transform.SetAsLastSibling();
            }

            UpdateOverlayPlacement(dropdownRoot);
            _searchField.SetTextWithoutNotify(_searchText);
            if (!_focusedThisOpen)
            {
                _focusedThisOpen = true;
                FocusSearchField();
            }

        }

        public void FocusSearchField()
        {
            if (_searchField == null)
            {
                return;
            }

            EventSystem.current?.SetSelectedGameObject(_searchField.gameObject);
            _searchField.ActivateInputField();
        }

        private void UpdateOverlayPlacement(GameObject dropdownRoot)
        {
            if (_searchOverlayRoot == null)
            {
                return;
            }

            RectTransform searchRect = _searchOverlayRoot.transform as RectTransform;
            if (searchRect == null)
            {
                return;
            }

            searchRect.anchoredPosition = new Vector2(0f, 2f);
            searchRect.sizeDelta = new Vector2(0f, SearchBarHeight);
        }

        private TextMeshProUGUI CreateTextElement(string name, Transform parent, string text, Color color)
        {
            GameObject textObject = new GameObject(name, typeof(RectTransform), typeof(TextMeshProUGUI));
            textObject.transform.SetParent(parent, false);

            RectTransform rect = textObject.GetComponent<RectTransform>();
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            TextMeshProUGUI textComponent = textObject.GetComponent<TextMeshProUGUI>();
            if (_styleSource != null)
            {
                textComponent.font = _styleSource.font;
                textComponent.fontSharedMaterial = _styleSource.fontSharedMaterial;
                textComponent.fontSize = _styleSource.fontSize;
                textComponent.enableWordWrapping = false;
            }
            else
            {
                textComponent.fontSize = 18f;
            }

            textComponent.text = text;
            textComponent.color = color;
            textComponent.raycastTarget = false;
            return textComponent;
        }

        private void CacheDropdownItems(GameObject dropdownRoot)
        {
            _items.Clear();

            foreach (Toggle toggle in dropdownRoot.GetComponentsInChildren<Toggle>(true))
            {
                TMP_Text label = toggle.GetComponentInChildren<TMP_Text>(true);
                if (label == null)
                {
                    continue;
                }

                RectTransform rowRect = toggle.transform as RectTransform;
                LayoutElement layout = toggle.GetComponent<LayoutElement>();
                _items.Add(new DropdownItemEntry
                {
                    Root = toggle.gameObject,
                    SearchText = Normalize(label.text),
                    Height = rowRect != null && rowRect.rect.height > 0f
                        ? rowRect.rect.height
                        : layout != null && layout.preferredHeight > 0f ? layout.preferredHeight : 30f
                });
            }
        }


        private void OnSearchValueChanged(string value)
        {
            _searchText = value ?? string.Empty;
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            if (_items.Count == 0) return;

            // Toggle only: VerticalLayoutGroup + ContentSizeFitter in TMP template
            // restack visible rows and size scroll content. Touching anchors/sizes fights layout.
            string[] tokens = Normalize(_searchText).Split(new char[] { (char)32 }, StringSplitOptions.RemoveEmptyEntries);
            bool hasSearch = tokens.Length > 0;
            int visibleCount = 0;
            foreach (DropdownItemEntry item in _items)
            {
                bool visible = !hasSearch || tokens.All(token => item.SearchText.Contains(token));
                item.Root.SetActive(visible);
                if (visible) visibleCount++;
            }

            // ponytail: fallback only if template Content has no LayoutGroup to restack rows.
            Transform content = _viewportRect == null ? null : _viewportRect.Find("Content");
            if (content != null && content.GetComponent<LayoutGroup>() == null && content is RectTransform contentRect)
            {
                float y = 0f;
                foreach (DropdownItemEntry item in _items)
                {
                    if (!item.Root.activeSelf) continue;
                    RectTransform row = item.Root.transform as RectTransform;
                    if (row == null) continue;
                    row.anchorMin = new Vector2(0f, 1f);
                    row.anchorMax = new Vector2(1f, 1f);
                    row.pivot = new Vector2(0.5f, 1f);
                    row.sizeDelta = new Vector2(0f, item.Height);
                    row.anchoredPosition = new Vector2(0f, -y);
                    y += item.Height;
                }
                contentRect.anchorMin = new Vector2(0f, 1f);
                contentRect.anchorMax = new Vector2(1f, 1f);
                contentRect.pivot = new Vector2(0.5f, 1f);
                contentRect.anchoredPosition = Vector2.zero;
                contentRect.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, Mathf.Max(1f, y));
            }

            // Jump to top once per search change; user scroll afterwards is untouched.
            ScrollRect scrollRect = _activeDropdownRoot == null
                ? null
                : _activeDropdownRoot.GetComponentInChildren<ScrollRect>(true);
            if (scrollRect != null)
            {
                // ScrollRect moves content by wheelDelta * scrollSensitivity pixels, so the template's
                // tuning (made for ~15 options) crawls through ~200 mounts. Scale it with list length:
                // a full list scrolls ~14x per notch, a short filtered list stays near template speed.
                if (_baseScrollSensitivity < 0f)
                {
                    _baseScrollSensitivity = scrollRect.scrollSensitivity;
                }
                scrollRect.scrollSensitivity = _baseScrollSensitivity * Mathf.Clamp(visibleCount / 15f, 1f, 16f);
                scrollRect.StopMovement();
                scrollRect.verticalNormalizedPosition = 1f;
            }
        }

        private static string Normalize(string value)
        {
            return (value ?? string.Empty).Trim().ToLowerInvariant();
        }

        private sealed class DropdownItemEntry
        {
            public GameObject Root;
            public string SearchText;
            public float Height;
        }
    }

}
