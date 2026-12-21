using System;
using System.Collections.Generic;
using IcarusII.Common.Protocol;
using IcarusII.Game.Tools;
using IcarusII.I18n;
using UnityEngine;
using UnityEngine.UI;

namespace IcarusII.UI
{
    /// <summary>
    /// 设定页「工具」分区：完整工具目录 + 开关；`mod` 页签改为列出其他 mod。
    ///
    /// 目录与开关以 sidecar 为权威：每次改动都发 tools.set，回执带回新目录；
    /// 列表只是把回执渲染到 prefab 的 tool-row 模板，并按 group 分节。
    /// mod 页签直接读本机的 PluginInfos 与 ModPolicy，不经过 sidecar。
    /// </summary>
    internal sealed class SettingsToolsPage
    {
        private const string ModGroup = "thirdparty";

        private static readonly string[] GroupOrder =
        {
            "game.read", "game.write", "kb", "blueprint", "other",
        };

        // 2026-12-20：与 mod 页共用的浅色原版灰蓝。旧蓝 #3D6680 和旧灰过深。
        private static readonly Color EnabledRowColor = new Color(83f / 255f, 119f / 255f, 136f / 255f, 0.85f);
        private static readonly Color DisabledRowColor = new Color(146f / 255f, 162f / 255f, 170f / 255f, 0.40f);
        private static readonly Color EnabledNameColor = new Color(232f / 255f, 241f / 255f, 246f / 255f, 1f);
        private static readonly Color EnabledIdColor = new Color(171f / 255f, 198f / 255f, 211f / 255f, 1f);
        private static readonly Color EnabledDescColor = new Color(188f / 255f, 209f / 255f, 220f / 255f, 1f);
        private static readonly Color DisabledNameColor = new Color(235f / 255f, 242f / 255f, 245f / 255f, 1f);
        private static readonly Color DisabledIdColor = new Color(211f / 255f, 223f / 255f, 229f / 255f, 1f);
        private static readonly Color DisabledDescColor = new Color(224f / 255f, 234f / 255f, 239f / 255f, 1f);
        // 顶部批量按钮与行内权限/状态按钮共用的实色按钮主题（取自原版蓝半透明底的实际合成色）。
        private static readonly Color ButtonFillReadonly = new Color(143f / 255f, 158f / 255f, 166f / 255f, 1f);
        private static readonly Color ButtonFillLimited = new Color(78f / 255f, 151f / 255f, 198f / 255f, 1f);
        private static readonly Color ButtonFillTakeover = new Color(192f / 255f, 123f / 255f, 96f / 255f, 1f);
        private static readonly Color ButtonFillEnabled = new Color(93f / 255f, 177f / 255f, 121f / 255f, 1f);
        private static readonly Color ButtonFillDisabled = new Color(143f / 255f, 158f / 255f, 166f / 255f, 1f);
        private static readonly Color ButtonText = new Color(243f / 255f, 247f / 255f, 249f / 255f, 1f);

        private sealed class RowBinding
        {
            public ToolCatalogEntryInfo Entry;
            public Text Name;
            public Text Id;
            public Text Description;
            public Text Access;
            public Text State;
            public Image AccessPill;
            public Image StatePill;
            public Button Toggle;
            public UISwitch Switch;
        }

        private sealed class ModEntry
        {
            public string Guid;
            public string Name;
            public string Version;
            public int ConfigCount;
            public bool LoadFailed;
            public bool Enabled;
            public string Permission;
            public AdapterStatus Adapter;
        }

        private readonly SettingsPageView _view;
        private readonly HashSet<string> _disabled = new HashSet<string>(StringComparer.Ordinal);
        private List<ToolCatalogEntryInfo> _catalog = new List<ToolCatalogEntryInfo>();
        private string _group;
        private string _search = string.Empty;
        private string _legend;
        private bool _loaded;
        private readonly List<Button> _modBulkButtons = new List<Button>();
        private readonly Dictionary<Button, Text> _chipCountTexts = new Dictionary<Button, Text>();
        private readonly Dictionary<Button, Image> _chipCountBacks = new Dictionary<Button, Image>();

        public SettingsToolsPage(SettingsPageView view)
        {
            _view = view;
            _legend = view.ToolsLegend != null ? view.ToolsLegend.text : string.Empty;
            Wire();
            InitChipBadges();
            CreateModBulkButtons();
            // 目录通常已随 ready 到达；没有就主动拉一次，切页时不再显示空表。
            EnsureLoaded();
        }

        private void Wire()
        {
            if (_view.ToolSearch != null)
                _view.ToolSearch.onValueChanged.AddListener(value =>
                {
                    _search = value ?? string.Empty;
                    Render();
                });
            BindChip(_view.ToolChipAll, null);
            BindChip(_view.ToolChipRead, "game.read");
            BindChip(_view.ToolChipWrite, "game.write");
            BindChip(_view.ToolChipKb, "kb");
            BindChip(_view.ToolChipBlueprint, "blueprint");
            BindChip(_view.ToolChipScript, "other");
            BindChip(_view.ToolChipThird, ModGroup);
            if (_view.ToolsEnableAll != null) _view.ToolsEnableAll.onClick.AddListener(EnableAll);
        }

        private void CreateModBulkButtons()
        {
            if (_view.ToolsEnableAll == null) return;
            var enableLabel = _view.ToolsEnableAll.GetComponentInChildren<Text>(true);
            if (enableLabel != null) enableLabel.text = Strings.Get("settings.tools.mod.bulk.enable");
            AddModBulkButton("mod-bulk-disable", Strings.Get("settings.tools.mod.bulk.disable"), DisableAllMods);
            AddModBulkButton("mod-bulk-readonly", Strings.Get("settings.tools.mod.bulk.readonly"),
                () => SetAllModPermissions(Protocol.PermissionReadonly));
            AddModBulkButton("mod-bulk-limited", Strings.Get("settings.tools.mod.bulk.limited"),
                () => SetAllModPermissions(Protocol.PermissionLimited));
            AddModBulkButton("mod-bulk-takeover", Strings.Get("settings.tools.mod.bulk.takeover"),
                () => SetAllModPermissions(Protocol.PermissionTakeover));
            // 批量按钮顺序：权限在前，启用/禁用放后。
            if (_modBulkButtons.Count == 4)
            {
                var first = _view.ToolsEnableAll.transform.GetSiblingIndex();
                _modBulkButtons[1].transform.SetSiblingIndex(first);
                _modBulkButtons[2].transform.SetSiblingIndex(first + 1);
                _modBulkButtons[3].transform.SetSiblingIndex(first + 2);
            }
            ApplyBulkButtonColors();
        }

        private void ApplyBulkButtonColors()
        {
            SetBulkButtonColor(_view.ToolsEnableAll, ButtonFillEnabled);
            foreach (var button in _modBulkButtons)
            {
                if (button.name == "mod-bulk-disable")
                    SetBulkButtonColor(button, ButtonFillDisabled);
                else if (button.name == "mod-bulk-readonly")
                    SetBulkButtonColor(button, ButtonFillReadonly);
                else if (button.name == "mod-bulk-limited")
                    SetBulkButtonColor(button, ButtonFillLimited);
                else if (button.name == "mod-bulk-takeover")
                    SetBulkButtonColor(button, ButtonFillTakeover);
            }
        }

        private static void SetBulkButtonColor(Button button, Color color)
        {
            if (button == null) return;
            button.transition = Selectable.Transition.None;
            var image = button.GetComponent<Image>();
            if (image == null) image = button.targetGraphic as Image;
            if (image != null) image.color = color;
            var label = button.GetComponentInChildren<Text>(true);
            if (label != null) label.color = new Color(243f / 255f, 247f / 255f, 249f / 255f, 1f);
        }

        private void AddModBulkButton(string name, string text, Action onClick)
        {
            var template = _view.ToolsEnableAll;
            var node = UnityEngine.Object.Instantiate(template.gameObject, template.transform.parent, false);
            node.name = name;
            var button = node.GetComponent<Button>();
            if (button == null)
            {
                UnityEngine.Object.Destroy(node);
                return;
            }
            button.onClick.RemoveAllListeners();
            button.onClick.AddListener(() => onClick());
            var label = node.GetComponentInChildren<Text>(true);
            if (label != null) label.text = text;
            node.SetActive(false);
            _modBulkButtons.Add(button);
        }

        private void BindChip(Button chip, string group)
        {
            if (chip == null) return;
            chip.onClick.AddListener(() => SetGroup(group));
        }

        public void EnsureLoaded()
        {
            if (_loaded) return;
            PullFromModelTab();
            if (_catalog.Count == 0)
            {
                // 老目录可能在 ready 里没带全；用一次 tools.set 把完整目录拉回来。
                if (!ModelSettingsTab.RequestToolsSet(_disabled))
                {
                    SetStatus(Strings.Get("settings.sessions.offline"), 3f);
                    return;
                }
            }
            _loaded = true;
            Render();
        }

        public void Tick()
        {
            if (_catalog.Count == 0 && Time.unscaledTime > _nextRetry)
            {
                _nextRetry = Time.unscaledTime + 2f;
                PullFromModelTab();
                if (_catalog.Count == 0 && ModelSettingsTab.RequestToolsSet(_disabled)) _loaded = true;
                if (_catalog.Count > 0) Render();
            }

            if (ModelSettingsTab.TakeToolsDirty())
            {
                PullFromModelTab();
                _loaded = true;
                Render();
            }
            if (_group == ModGroup && _modVersion != ModManifest.Version) Render();

            var state = ModelSettingsTab.TakeToolsStateResult();
            if (state != null && state.Ok)
            {
                _disabled.Clear();
                foreach (var name in state.Disabled) _disabled.Add(name);
                if (state.ToolCatalog.Count > 0) _catalog = new List<ToolCatalogEntryInfo>(state.ToolCatalog);
                _loaded = true;
                Render();
                SetStatus(Strings.Get("settings.tools.saved"), 2f);
            }
            if (!string.IsNullOrEmpty(_status) && Time.unscaledTime > _statusUntil) ClearStatus();
        }

        private float _nextRetry;
        private string _status;
        private float _statusUntil;
        private int _modVersion = -1;

        private void PullFromModelTab()
        {
            var catalog = ModelSettingsTab.CurrentToolCatalog;
            if (catalog != null && catalog.Count > 0) _catalog = new List<ToolCatalogEntryInfo>(catalog);
            _disabled.Clear();
            var disabled = ModelSettingsTab.CurrentDisabledTools;
            if (disabled != null)
            {
                foreach (var name in disabled) _disabled.Add(name);
            }
        }

        private void SetGroup(string group)
        {
            _group = group;
            Render();
        }

        private void EnableAll()
        {
            if (_group == ModGroup)
            {
                EnableAllMods();
                return;
            }
            _disabled.Clear();
            Save();
        }

        private void EnableAllMods()
        {
            SetAllModsEnabled(true);
        }

        private void DisableAllMods()
        {
            SetAllModsEnabled(false);
        }

        private void SetAllModsEnabled(bool enabled)
        {
            foreach (var info in ModBridge.AllPlugins())
            {
                var guid = info.Metadata.GUID;
                if (!string.IsNullOrEmpty(guid)) ModPolicy.SetEnabled(guid, enabled);
            }
            ModManifest.Reset();
            Plugin.Instance?.NotifyExtensionsChanged();
            Render();
        }

        private void SetAllModPermissions(string permission)
        {
            foreach (var info in ModBridge.AllPlugins())
            {
                var guid = info.Metadata.GUID;
                if (!string.IsNullOrEmpty(guid)) ModPolicy.SetPermission(guid, permission);
            }
            Render();
        }

        private void Toggle(ToolCatalogEntryInfo entry)
        {
            if (!_disabled.Remove(entry.Name)) _disabled.Add(entry.Name);
            Save();
        }

        private void ToggleMod(string guid)
        {
            ModPolicy.SetEnabled(guid, !ModPolicy.IsEnabled(guid));
            ModManifest.Reset();
            Plugin.Instance?.NotifyExtensionsChanged();
            Render();
        }

        private void CycleModPermission(string guid)
        {
            ModPolicy.CyclePermission(guid);
            Render();
        }

        private void Save()
        {
            var list = new List<string>(_disabled);
            Render();
            if (ModelSettingsTab.RequestToolsSet(list)) return;
            PullFromModelTab();
            Render();
            SetStatus(Strings.Get("settings.sessions.offline"), 3f);
        }

        private void Render()
        {
            if (_view.ToolsList == null) return;
            ClearChildren(_view.ToolsList);

            if (_group == ModGroup)
            {
                RenderMods();
                RenderChips();
                return;
            }

            var shown = 0;
            foreach (var group in GroupOrder)
            {
                var entries = new List<ToolCatalogEntryInfo>();
                foreach (var entry in _catalog)
                {
                    var entryGroup = GroupOf(entry);
                    if (entryGroup == ModGroup || entryGroup != group) continue;
                    if (!Matches(entry)) continue;
                    entries.Add(entry);
                }
                if (entries.Count == 0) continue;
                if (_view.ToolGapTemplate != null && shown > 0)
                    Instantiate(_view.ToolGapTemplate, _view.ToolsList, "tool-gap");
                AddGroupTitle(group, entries.Count);
                foreach (var entry in entries)
                {
                    RenderRow(entry);
                    shown++;
                }
            }
            if (shown == 0) AddEmptyRow(Strings.Get("settings.tools.empty"));

            RenderChips();
            if (_view.ToolsLegend != null && string.IsNullOrEmpty(_status))
            {
                var visible = 0;
                var off = 0;
                foreach (var entry in _catalog)
                {
                    if (GroupOf(entry) == ModGroup) continue;
                    visible++;
                    if (_disabled.Contains(entry.Name)) off++;
                }
                _view.ToolsLegend.text = $"{_legend}  {Strings.Get("settings.tools.count", visible, off)}";
            }
        }

        private void RenderMods()
        {
            var mods = new List<ModEntry>();
            foreach (var info in ModBridge.AllPlugins())
            {
                var guid = info.Metadata.GUID ?? string.Empty;
                if (guid.Length == 0) continue;
                mods.Add(new ModEntry
                {
                    Guid = guid,
                    Name = info.Metadata.Name ?? guid,
                    Version = info.Metadata.Version?.ToString() ?? string.Empty,
                    ConfigCount = info.Instance?.Config is null ? 0 : ModBridge.Entries(info).Count,
                    LoadFailed = info.Instance is null,
                    Enabled = ModPolicy.IsEnabled(guid),
                    Permission = ModPolicy.PermissionFor(guid),
                    Adapter = ModManifest.StatusFor(guid),
                });
            }

            mods.Sort((a, b) =>
            {
                var byName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                return byName != 0 ? byName : string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase);
            });

            var enabled = 0;
            foreach (var mod in mods) if (mod.Enabled) enabled++;

            var visibleMods = new List<ModEntry>();
            foreach (var mod in mods) if (MatchesMod(mod)) visibleMods.Add(mod);
            if (visibleMods.Count > 0) AddGroupTitle(ModGroup, visibleMods.Count);
            foreach (var mod in visibleMods) RenderModRow(mod);
            if (visibleMods.Count == 0) AddEmptyRow(Strings.Get("settings.tools.mod.empty"));

            if (_view.ToolsLegend != null)
                _view.ToolsLegend.text =
                    $"{Strings.Get("settings.tools.mod.legend")}  " +
                    $"{Strings.Get("settings.tools.mod.count", mods.Count, enabled)}\n{_legend}";
            _modVersion = ModManifest.Version;
        }

        private bool Matches(ToolCatalogEntryInfo entry)
        {
            // 顶栏分类：分组筛选必须在这里生效；Render 只负责按 GroupOrder 分节。
            if (_group is not null && GroupOf(entry) != _group) return false;

            var query = (_search ?? string.Empty).Trim();
            if (query.Length == 0) return true;
            if (!string.IsNullOrEmpty(entry.Name)
                && entry.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(entry.Label)
                && entry.Label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private bool MatchesMod(ModEntry mod)
        {
            var query = (_search ?? string.Empty).Trim();
            if (query.Length == 0) return true;
            return (!string.IsNullOrEmpty(mod.Name)
                    && mod.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                || mod.Guid.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GroupOf(ToolCatalogEntryInfo entry)
        {
            var group = entry.Group;
            if (group == "game.read" || group == "game.write" || group == "kb"
                || group == "blueprint" || group == ModGroup) return group;
            // 旧 sidecar 的 script/ask 与未知分组统一进「其他」。
            if (group == "script" || group == "ask" || group == "other") return "other";
            // 旧 sidecar 没有 group 字段：按风险粗分，至少不会全部堆到「其他」。
            if (string.IsNullOrEmpty(group)) return entry.Risk > 0 ? "game.write" : "game.read";
            return "other";
        }

        private void AddGroupTitle(string group, int count)
        {
            var template = _view.ToolGroupTitleTemplate;
            if (template == null) return;
            var node = Instantiate(template, _view.ToolsList, "group-title");
            var text = node.GetComponent<Text>();
            if (text != null) text.text = $"{GroupLabel(group)} · {count}";
        }

        private static string GroupLabel(string group)
        {
            switch (group)
            {
                case "game.read": return Strings.Get("settings.tools.group.read");
                case "game.write": return Strings.Get("settings.tools.group.write");
                case "kb": return Strings.Get("settings.tools.group.kb");
                case "blueprint": return Strings.Get("settings.tools.group.bp");
                case ModGroup: return Strings.Get("settings.tools.group.third");
                default: return Strings.Get("settings.tools.group.other");
            }
        }

        private void RenderRow(ToolCatalogEntryInfo entry)
        {
            var node = NewRow();
            if (node == null) return;
            var enabled = !_disabled.Contains(entry.Name);
            var row = BindRow(node);
            row.Entry = entry;
            var templateState = row.State;

            var rowLayout = node.GetComponent<HorizontalLayoutGroup>();
            if (rowLayout != null) rowLayout.padding.left = 0;
            var rowBg = node.GetComponent<Image>();
            if (rowBg != null)
            {
                rowBg.color = enabled ? EnabledRowColor : DisabledRowColor;
                rowBg.raycastTarget = true;
            }
            if (row.Name != null)
            {
                row.Name.text = string.IsNullOrEmpty(entry.Label) ? entry.Name : entry.Label;
                row.Name.color = enabled ? EnabledNameColor : DisabledNameColor;
            }
            if (row.Id != null)
            {
                var builtin = string.IsNullOrEmpty(entry.Source) || entry.Source == "builtin";
                row.Id.text = builtin
                    ? entry.Name
                    : $"{entry.Name} · {Strings.Get("settings.tools.source", entry.SourceName ?? entry.Source)}";
                row.Id.color = enabled ? EnabledIdColor : DisabledIdColor;
            }
            if (row.Description != null)
            {
                row.Description.text = entry.Description ?? string.Empty;
                row.Description.gameObject.SetActive(!string.IsNullOrEmpty(row.Description.text));
                row.Description.color = enabled ? EnabledDescColor : DisabledDescColor;
            }
            if (row.Access != null)
            {
                row.Access.text = AccessLabel(entry.Risk);
                row.Access.fontSize = 16;
                row.Access.fontStyle = FontStyle.Normal;
                row.Access.color = ButtonText;
                row.Access.horizontalOverflow = HorizontalWrapMode.Overflow;
                row.Access.verticalOverflow = VerticalWrapMode.Overflow;
            }
            if (row.AccessPill != null)
            {
                row.AccessPill.color = ButtonFillForRisk(entry.Risk);
                var accessLayout = row.AccessPill.GetComponent<LayoutElement>();
                if (accessLayout != null)
                {
                    accessLayout.preferredWidth = 112f;
                    accessLayout.preferredHeight = 36f;
                    accessLayout.flexibleWidth = 0f;
                }
            }
            if (row.Switch != null) row.Switch.SetToggleNoEvent(enabled);
            if (row.Toggle != null) row.Toggle.gameObject.SetActive(false);
            if (row.StatePill == null && row.AccessPill != null)
            {
                var stateGo = UnityEngine.Object.Instantiate(row.AccessPill.gameObject, node.transform, false);
                stateGo.name = "tool-state-pill";
                row.StatePill = stateGo.GetComponent<Image>();
                row.State = stateGo.GetComponentInChildren<Text>(true);
                var stateButton = stateGo.GetComponent<Button>();
                if (stateButton != null)
                {
                    stateButton.onClick.RemoveAllListeners();
                    stateButton.onClick.AddListener(() => Toggle(row.Entry));
                }
                var stateLayout = stateGo.GetComponent<LayoutElement>();
                if (stateLayout != null)
                {
                    stateLayout.preferredWidth = 112f;
                    stateLayout.preferredHeight = 36f;
                    stateLayout.flexibleWidth = 0f;
                }
                if (row.State != null)
                {
                    row.State.fontSize = 16;
                    row.State.fontStyle = FontStyle.Normal;
                    row.State.horizontalOverflow = HorizontalWrapMode.Overflow;
                    row.State.verticalOverflow = VerticalWrapMode.Overflow;
                }
            }
            if (row.State != null)
            {
                row.State.text = enabled
                    ? Strings.Get("settings.tools.mod.enabled")
                    : Strings.Get("settings.tools.mod.disabled");
                row.State.color = ButtonText;
                if (row.StatePill != null) row.StatePill.color = enabled ? ButtonFillEnabled : ButtonFillDisabled;
            }
            if (templateState != null && templateState != row.State) templateState.gameObject.SetActive(false);
            var accessPill = row.AccessPill != null ? row.AccessPill.transform : null;
            if (accessPill != null) accessPill.SetParent(node.transform, false);
            if (row.StatePill != null) row.StatePill.transform.SetAsLastSibling();
            var barGo = new GameObject("tool-permission-bar", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            barGo.transform.SetParent(node.transform, false);
            var barImage = barGo.GetComponent<Image>();
            if (barImage != null)
            {
                barImage.color = AccessColor(entry.Risk);
                barImage.raycastTarget = false;
            }
            var barLayout = barGo.GetComponent<LayoutElement>();
            barLayout.preferredWidth = 8f;
            barLayout.preferredHeight = 36f;
            barLayout.flexibleWidth = 0f;
            barLayout.flexibleHeight = 1f;
            barGo.transform.SetAsFirstSibling();
            var rowButton = node.GetComponent<Button>();
            if (rowButton == null) rowButton = node.AddComponent<Button>();
            rowButton.targetGraphic = rowBg;
            rowButton.transition = Selectable.Transition.None;
            rowButton.onClick.AddListener(() => Toggle(row.Entry));
        }

        private void RenderModRow(ModEntry mod)
        {
            var node = NewRow();
            if (node == null) return;
            var row = BindRow(node);
            if (row.Toggle != null) row.Toggle.gameObject.SetActive(false);
            var rowLayout = node.GetComponent<HorizontalLayoutGroup>();
            if (rowLayout != null) rowLayout.padding.left = 0;
            var rowBg = node.GetComponent<Image>();
            if (rowBg != null)
            {
                rowBg.color = mod.Enabled ? EnabledRowColor : DisabledRowColor;
                rowBg.raycastTarget = true;
            }
            if (row.Name != null)
            {
                row.Name.text = mod.Name;
                row.Name.color = mod.Enabled ? EnabledNameColor : DisabledNameColor;
                row.Name.horizontalOverflow = HorizontalWrapMode.Overflow;
                row.Name.verticalOverflow = VerticalWrapMode.Overflow;
                var nameLayout = row.Name.GetComponent<LayoutElement>();
                if (nameLayout != null)
                {
                    nameLayout.preferredWidth = 600f;
                    nameLayout.flexibleWidth = 1f;
                }
            }
            if (row.Id != null)
            {
                var version = string.IsNullOrEmpty(mod.Version) ? string.Empty : $" · v{mod.Version}";
                row.Id.text = $"{mod.Guid}{version} · {mod.ConfigCount} 个配置项";
                row.Id.color = mod.Enabled ? EnabledIdColor : DisabledIdColor;
            }
            if (row.Description != null)
            {
                row.Description.text = AdapterLabel(mod.Adapter);
                row.Description.gameObject.SetActive(true);
                row.Description.color = mod.Enabled ? EnabledDescColor : DisabledDescColor;
            }
            var templateState = row.State;
            if (row.StatePill == null && row.AccessPill != null)
            {
                var stateGo = UnityEngine.Object.Instantiate(row.AccessPill.gameObject, node.transform, false);
                stateGo.name = "mod-state-pill";
                row.StatePill = stateGo.GetComponent<Image>();
                row.State = stateGo.GetComponentInChildren<Text>(true);
                var stateButton = stateGo.GetComponent<Button>();
                if (stateButton != null)
                {
                    stateButton.onClick.RemoveAllListeners();
                    stateButton.onClick.AddListener(() => ToggleMod(mod.Guid));
                }
                var stateLayout = stateGo.GetComponent<LayoutElement>();
                if (stateLayout != null)
                {
                    stateLayout.preferredWidth = 112f;
                    stateLayout.preferredHeight = 36f;
                    stateLayout.flexibleWidth = 0f;
                }
                if (row.State != null)
                {
                    row.State.fontSize = 16;
                    row.State.fontStyle = FontStyle.Normal;
                    row.State.horizontalOverflow = HorizontalWrapMode.Overflow;
                    row.State.verticalOverflow = VerticalWrapMode.Overflow;
                }
            }
            if (row.State != null)
            {
                row.State.text = mod.Enabled
                    ? Strings.Get("settings.tools.mod.enabled")
                    : Strings.Get("settings.tools.mod.disabled");
                row.State.color = ButtonText;
                if (row.StatePill != null)
                    row.StatePill.color = mod.Enabled ? ButtonFillEnabled : ButtonFillDisabled;
            }
            if (templateState != null && templateState != row.State) templateState.gameObject.SetActive(false);
            if (row.Access != null)
            {
                row.Access.text = TierLabel(mod.Permission);
                row.Access.fontSize = 16;
                row.Access.fontStyle = FontStyle.Normal;
                row.Access.color = ButtonText;
                row.Access.horizontalOverflow = HorizontalWrapMode.Overflow;
                row.Access.verticalOverflow = VerticalWrapMode.Overflow;
            }
            if (row.AccessPill != null)
            {
                row.AccessPill.color = ButtonFillForPermission(mod.Permission);
                var accessLayout = row.AccessPill.GetComponent<LayoutElement>();
                if (accessLayout != null)
                {
                    accessLayout.preferredWidth = 112f;
                    accessLayout.preferredHeight = 36f;
                    accessLayout.flexibleWidth = 0f;
                }
            }
            var pillButton = FindComponent<Button>(node.transform, "info/name-row/access-pill");
            if (pillButton != null) pillButton.onClick.AddListener(() => CycleModPermission(mod.Guid));
            var accessPill = row.AccessPill != null ? row.AccessPill.transform : null;
            if (accessPill != null) accessPill.SetParent(node.transform, false);
            if (row.StatePill != null) row.StatePill.transform.SetAsLastSibling();
            var barGo = new GameObject("mod-permission-bar", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            barGo.transform.SetParent(node.transform, false);
            var barImage = barGo.GetComponent<Image>();
            if (barImage != null)
            {
                barImage.color = TierBlockColor(mod.Permission);
                barImage.raycastTarget = false;
            }
            var barLayout = barGo.GetComponent<LayoutElement>();
            barLayout.preferredWidth = 8f;
            barLayout.preferredHeight = 36f;
            barLayout.flexibleWidth = 0f;
            barLayout.flexibleHeight = 1f;
            barGo.transform.SetAsFirstSibling();
            var rowButton = node.GetComponent<Button>();
            if (rowButton == null) rowButton = node.AddComponent<Button>();
            rowButton.targetGraphic = rowBg;
            rowButton.transition = Selectable.Transition.None;
            rowButton.onClick.AddListener(() => ToggleMod(mod.Guid));
        }

        private GameObject NewRow()
        {
            var template = _view.ToolRowTemplate;
            return template == null ? null : Instantiate(template, _view.ToolsList, "tool-row");
        }

        private static RowBinding BindRow(GameObject node)
        {
            return new RowBinding
            {
                Name = FindText(node.transform, "info/name-row/name"),
                Id = FindText(node.transform, "info/id"),
                Description = FindText(node.transform, "info/desc"),
                Access = FindText(node.transform, "info/name-row/access-pill/access"),
                State = FindText(node.transform, "state"),
                AccessPill = FindComponent<Image>(node.transform, "info/name-row/access-pill"),
                Toggle = FindComponent<Button>(node.transform, "toggle"),
                Switch = FindComponent<UISwitch>(node.transform, "toggle"),
            };
        }

        private static string AdapterLabel(AdapterStatus status)
        {
            switch (status.Kind)
            {
                case AdapterKind.Builtin:
                    return Strings.Get("settings.tools.mod.adapter.builtin", status.ToolCount);
                case AdapterKind.Bundled:
                    return Strings.Get("settings.tools.mod.adapter.bundled", status.ToolCount);
                case AdapterKind.External:
                    return Strings.Get("settings.tools.mod.adapter.external", status.ToolCount);
                case AdapterKind.Ai:
                    return Strings.Get("settings.tools.mod.adapter.ai", status.ToolCount);
                case AdapterKind.VersionMismatch:
                    return Strings.Get("settings.tools.mod.adapter.mismatch");
                case AdapterKind.Invalid:
                    return Strings.Get("settings.tools.mod.adapter.invalid");
                case AdapterKind.Unavailable:
                    return Strings.Get("settings.tools.mod.adapter.unavailable");
                default:
                    return Strings.Get("settings.tools.mod.adapter.none");
            }
        }

        private static string TierLabel(string tier)
        {
            if (tier == Protocol.PermissionTakeover) return Strings.Get("settings.tools.access.takeover");
            if (tier == Protocol.PermissionReadonly) return Strings.Get("settings.tools.access.readonly");
            return Strings.Get("settings.tools.access.limited");
        }

        private static Color TierColor(string tier)
        {
            if (tier == Protocol.PermissionTakeover) return new Color(0.99f, 0.59f, 0.37f, 1f);
            if (tier == Protocol.PermissionReadonly) return new Color(0.72f, 0.72f, 0.72f, 1f);
            return new Color(0.35f, 0.75f, 1f, 1f);
        }

        private static Color TierBlockColor(string tier)
        {
            if (tier == Protocol.PermissionTakeover) return new Color(255f / 255f, 150f / 255f, 94f / 255f, 1f);
            if (tier == Protocol.PermissionReadonly) return new Color(125f / 255f, 143f / 255f, 153f / 255f, 1f);
            return new Color(90f / 255f, 191f / 255f, 255f / 255f, 1f);
        }

        private static Color StateAccentColor(bool enabled, float alpha = 1f)
        {
            var color = enabled
                ? new Color(115f / 255f, 229f / 255f, 140f / 255f, 1f)
                : new Color(188f / 255f, 202f / 255f, 210f / 255f, 1f);
            return WithAlpha(color, alpha);
        }

        private static Color WithAlpha(Color color, float alpha)
        {
            return new Color(color.r, color.g, color.b, alpha);
        }

        private void InitChipBadges()
        {
            SetupChipBadge(_view.ToolChipAll, 84f);
            SetupChipBadge(_view.ToolChipRead, 94f);
            SetupChipBadge(_view.ToolChipWrite, 94f);
            SetupChipBadge(_view.ToolChipKb, 104f);
            SetupChipBadge(_view.ToolChipBlueprint, 90f);
            SetupChipBadge(_view.ToolChipScript, 86f);
            SetupChipBadge(_view.ToolChipThird, 96f);
        }

        private void SetupChipBadge(Button chip, float width)
        {
            if (chip == null || _chipCountTexts.ContainsKey(chip)) return;
            chip.transition = Selectable.Transition.None;
            var label = chip.transform.Find("label")?.GetComponent<Text>();
            if (label == null) return;
            label.alignment = TextAnchor.MiddleLeft;
            label.rectTransform.offsetMin = new Vector2(8f, 0f);
            label.rectTransform.offsetMax = new Vector2(-28f, 0f);
            var le = chip.GetComponent<LayoutElement>();
            if (le != null) le.preferredWidth = width;

            var bgGo = new GameObject("chip-count-bg", typeof(RectTransform), typeof(Image));
            var bgRt = bgGo.GetComponent<RectTransform>();
            bgRt.SetParent(chip.transform, false);
            bgRt.anchorMin = bgRt.anchorMax = new Vector2(1f, 0.5f);
            bgRt.pivot = new Vector2(1f, 0.5f);
            bgRt.anchoredPosition = new Vector2(-4f, 0f);
            bgRt.sizeDelta = new Vector2(22f, 18f);
            var bgImg = bgGo.GetComponent<Image>();
            bgImg.sprite = null;
            bgImg.color = new Color(0f, 0f, 0f, 0.2f);
            bgImg.raycastTarget = false;

            var tGo = new GameObject("count", typeof(RectTransform), typeof(Text));
            var tRt = tGo.GetComponent<RectTransform>();
            tRt.SetParent(bgRt, false);
            tRt.anchorMin = Vector2.zero;
            tRt.anchorMax = Vector2.one;
            tRt.offsetMin = Vector2.zero;
            tRt.offsetMax = Vector2.zero;
            var count = tGo.GetComponent<Text>();
            count.font = label.font;
            count.fontSize = 12;
            count.fontStyle = FontStyle.Normal;
            count.alignment = TextAnchor.MiddleCenter;
            count.color = new Color(1f, 1f, 1f, 0.76f);
            count.raycastTarget = false;
            count.horizontalOverflow = HorizontalWrapMode.Overflow;
            count.verticalOverflow = VerticalWrapMode.Overflow;
            count.text = "0";
            _chipCountTexts[chip] = count;
            _chipCountBacks[chip] = bgImg;
        }

        private void RefreshChipCounts()
        {
            var counts = new Dictionary<string, int>();
            var total = 0;
            foreach (var entry in _catalog)
            {
                var group = GroupOf(entry);
                if (group == ModGroup) continue;
                total++;
                int n;
                counts.TryGetValue(group, out n);
                counts[group] = n + 1;
            }
            var mods = 0;
            foreach (var info in ModBridge.AllPlugins())
                if (!string.IsNullOrEmpty(info.Metadata.GUID)) mods++;
            SetChipCount(_view.ToolChipAll, total);
            SetChipCount(_view.ToolChipRead, CountOf(counts, "game.read"));
            SetChipCount(_view.ToolChipWrite, CountOf(counts, "game.write"));
            SetChipCount(_view.ToolChipKb, CountOf(counts, "kb"));
            SetChipCount(_view.ToolChipBlueprint, CountOf(counts, "blueprint"));
            SetChipCount(_view.ToolChipScript, CountOf(counts, "other"));
            SetChipCount(_view.ToolChipThird, mods);
        }

        private static int CountOf(Dictionary<string, int> counts, string key)
        {
            int n;
            return counts.TryGetValue(key, out n) ? n : 0;
        }

        private void SetChipCount(Button chip, int count)
        {
            Text text;
            if (chip != null && _chipCountTexts.TryGetValue(chip, out text) && text != null)
                text.text = count.ToString();
        }

        private void RenderChips()
        {
            RefreshChipCounts();
            TintChip(_view.ToolChipAll, _group is null);
            TintChip(_view.ToolChipRead, _group == "game.read");
            TintChip(_view.ToolChipWrite, _group == "game.write");
            TintChip(_view.ToolChipKb, _group == "kb");
            TintChip(_view.ToolChipBlueprint, _group == "blueprint");
            TintChip(_view.ToolChipScript, _group == "other");
            TintChip(_view.ToolChipThird, _group == ModGroup);
            var showModBulk = _group == ModGroup;
            foreach (var button in _modBulkButtons)
            {
                if (button != null) button.gameObject.SetActive(showModBulk);
            }
            ApplyBulkButtonColors();
        }

        private void TintChip(Button chip, bool on)
        {
            if (chip == null) return;
            if (chip.targetGraphic is Image image)
                image.color = on ? new Color(0.353f, 0.749f, 1f, 0.35f) : new Color(0f, 0f, 0f, 0.38f);
            var label = chip.transform.Find("label")?.GetComponent<Text>();
            if (label != null)
                label.color = on ? new Color(0.91f, 0.97f, 1f, 1f) : new Color(1f, 1f, 1f, 0.78f);
            Text count;
            if (_chipCountTexts.TryGetValue(chip, out count) && count != null)
                count.color = on ? new Color(0.91f, 0.97f, 1f, 1f) : new Color(1f, 1f, 1f, 0.76f);
            Image bg;
            if (_chipCountBacks.TryGetValue(chip, out bg) && bg != null)
                bg.color = on ? new Color(1f, 1f, 1f, 0.14f) : new Color(0f, 0f, 0f, 0.20f);
        }

        private static string AccessLabel(int risk)
        {
            if (risk >= 2) return Strings.Get("settings.tools.access.takeover");
            if (risk == 1) return Strings.Get("settings.tools.access.limited");
            return Strings.Get("settings.tools.access.readonly");
        }

        private static Color AccessColor(int risk)
        {
            if (risk >= 2) return new Color(0.99f, 0.59f, 0.37f, 1f);
            if (risk == 1) return new Color(0.35f, 0.75f, 1f, 1f);
            return new Color(125f / 255f, 143f / 255f, 153f / 255f, 1f);
        }

        private static Color ButtonFillForRisk(int risk)
        {
            if (risk >= 2) return ButtonFillTakeover;
            if (risk == 1) return ButtonFillLimited;
            return ButtonFillReadonly;
        }

        private static Color ButtonFillForPermission(string tier)
        {
            if (tier == Protocol.PermissionTakeover) return ButtonFillTakeover;
            if (tier == Protocol.PermissionReadonly) return ButtonFillReadonly;
            return ButtonFillLimited;
        }

        private void SetStatus(string text, float seconds)
        {
            _status = text;
            _statusUntil = Time.unscaledTime + seconds;
            if (_view.ToolsLegend != null) _view.ToolsLegend.text = text;
        }

        private void ClearStatus()
        {
            _status = null;
            if (_view.ToolsLegend != null) _view.ToolsLegend.text = _legend;
        }

        private void AddEmptyRow(string text)
        {
            var node = NewRow();
            if (node == null) return;
            node.name = "tool-empty";
            var name = FindText(node.transform, "info/name-row/name");
            if (name != null) name.text = text;
            var id = FindText(node.transform, "info/id");
            if (id != null) id.text = string.Empty;
            var desc = FindText(node.transform, "info/desc");
            if (desc != null) desc.gameObject.SetActive(false);
            var pill = node.transform.Find("info/name-row/access-pill");
            if (pill != null) pill.gameObject.SetActive(false);
            var toggle = node.transform.Find("toggle");
            if (toggle != null) toggle.gameObject.SetActive(false);
        }

        private static GameObject Instantiate(GameObject template, RectTransform parent, string name)
        {
            var node = UnityEngine.Object.Instantiate(template, parent, false);
            node.name = name;
            node.SetActive(true);
            return node;
        }

        private static void ClearChildren(RectTransform parent)
        {
            for (var i = parent.childCount - 1; i >= 0; i--)
                UnityEngine.Object.Destroy(parent.GetChild(i).gameObject);
        }

        private static Text FindText(Transform root, string path)
        {
            var node = root.Find(path);
            return node != null ? node.GetComponent<Text>() : null;
        }

        private static T FindComponent<T>(Transform root, string path) where T : Component
        {
            var node = root.Find(path);
            return node != null ? node.GetComponent<T>() : null;
        }
    }
}
