using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using IcarusII.I18n;
using IcarusII.Common.Json;
using IcarusII.Common.Protocol;
using IcarusII.Common.Transport;
using IcarusII.Core;
using NGPT;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace IcarusII.UI
{
    /// <summary>
    /// 往**游戏原生的设置窗口**（`UIOptionWindow`）里注入一个"模型"页签。
    ///
    /// M3 起这一页按 DSH Web UI 的模型页组织：
    ///   * 左栏是**供应商**列表（名称 + 密钥状态点），一个供应商一行；
    ///   * 右栏是当前供应商的编辑卡片：API 密钥、API 地址、模型列表（可增删）、
    ///     点模型行把它设为当前模型；
    ///   * 修改先留在草稿里，点窗口右下角原生的「应用设置」才提交给 sidecar。
    ///
    /// 外部页签不写入原版数组：复用原版滑块和当前索引，单独控制自己的页面。
    ///
    /// 页面本体是 `Assets/IcarusII/SettingsPage.prefab`：这里只克隆内容根、
    /// 实例化 prefab、按节点名绑定控件，并往列表里克隆 prefab 自带的行模板。
    /// </summary>
    internal static class ModelSettingsTab
    {
        private const float TabWidth = 160f;

        private const string DefaultProvider = "deepseek";
        private const string DefaultModel = "deepseek-v4-flash";

        // 预设下拉框的第一项永远是「自定义…」：目录没拉到、目录里没有玩家要的供应商，
        // 都还有一条明确的出口（手填 ID / API 地址）。它的 ItemsData 用 -1 区分目录项。
        private const int CustomPresetData = -1;

        private static readonly List<ProviderCatalogEntry> _presetProviders = new List<ProviderCatalogEntry>();

        // 原生文字/控件取值：label 18px、#FFFFFFC8（200/255）。
        private static readonly Color LabelColor = new Color(1f, 1f, 1f, 200f / 255f);
        private static readonly Color DimColor = new Color(1f, 1f, 1f, 0.58f);
        private static readonly Color PlaceholderColor = new Color(1f, 1f, 1f, 0.5f);
        private static readonly Color HintColor = new Color(1f, 1f, 1f, 0.686f);
        private static readonly Color HintWarnColor = new Color(0.991f, 0.59f, 0.369f, 0.686f);
        private static readonly Color HintOkColor = new Color(0.45f, 0.90f, 0.55f, 0.686f);
        private static readonly Color RowBgColor = new Color(1f, 1f, 1f, 0.04f);
        private static readonly Color RowSelectedColor = new Color(0.35f, 0.75f, 1f, 0.16f);
        private static readonly Color KeyOkColor = new Color(0.45f, 0.90f, 0.55f, 1f);
        private static readonly Color KeyMissingColor = new Color(1f, 0.59f, 0.37f, 1f);

        private static readonly Color InactiveTabColor = new Color(1f, 1f, 1f, 0.55f);
        private static UIOptionWindow _window;
        private static UIOptionWindow _failedWindow;
        private static UIButton _tabButton;
        private static Text _tabLabel;
        private static Tweener _tabContent;
        private static UIButton _applyButton;
        private static int _index = -1;
        private static MethodInfo _clickTab;
        private static MethodInfo _setTabIndex;
        private static AccessTools.FieldRef<UIOptionWindow, int> _readTabIndex;
        private static SidecarClient _client;
        private static bool _refreshPending;

        private static Font _font;
        private static SettingsPageView _view;
        private static SettingsKeysPage _keysPage;
        private static SettingsSessionsPage _sessionsPage;
        private static SettingsToolsPage _toolsPage;
        private static int _settingsFrame;

        // ---- 草稿（点「应用设置」前不落盘）----
        private sealed class ModelDraft
        {
            public string Id;
            public string Name;
        }

        private sealed class ProviderDraft
        {
            public string Id;
            public string Name;
            public bool HasKey;
            public string ApiKey = string.Empty;
            public string BaseUrl = string.Empty;
            public readonly List<ModelDraft> Models = new List<ModelDraft>();
            public bool IsActive;
        }

        private static readonly List<ProviderDraft> _providers = new List<ProviderDraft>();
        private static readonly HashSet<string> _removed = new HashSet<string>(StringComparer.Ordinal);
        private static string _selectedProvider = string.Empty;
        private static string _activeProvider = string.Empty;
        private static string _activeModel = string.Empty;
        private static bool _dirty;
        private static bool _suppressFieldEvents;

        // ---- 控件引用 ----
        private static RectTransform _providerList;
        private static RectTransform _modelList;
        private static Text _editorTitle;
        private static Image _keyDot;
        private static Text _modelCount;
        private static Text _editorHint;
        private static InputField _apiKeyField;
        private static InputField _baseUrlField;
        private static InputField _addProviderField;
        private static InputField _addModelField;
        private static Text _hint;
        private static UIComboBox _presetCombo;
        private static bool _suppressPresetEvent;
        private static bool _providerCatalogLoaded;
        private static volatile ProviderCatalogResult _providerCatalogResult;
        private static volatile bool _providerCatalogPending;
        private static string _providerCatalogRequestId;

        // ---- A.14 设定页：工具开关 / 会话索引 / 导出 ----
        private static volatile List<ToolCatalogEntryInfo> _toolCatalog = new List<ToolCatalogEntryInfo>();
        private static volatile List<string> _disabledTools = new List<string>();
        private static volatile ToolsStateInfo _toolsStateResult;
        private static volatile List<ToolCatalogEntryInfo> _toolsCatalogResult;
        private static volatile bool _toolsDirty;
        private static string _toolsSetRequestId;
        private static volatile ConversationsIndexedInfo _conversationsIndexResult;
        private static string _conversationsIndexRequestId;
        private static volatile bool _conversationsDirty;
        private static volatile ConversationsExportedInfo _conversationExportResult;
        private static string _conversationExportRequestId;
        private static string _conversationRenameRequestId;
        private static string _conversationDeleteRequestId;
        private static volatile string _conversationActionError;
        private static volatile JsonValue _toolCatalogPayload;

        // ---- Key 检测 ----
        private static Button _testKeyButton;
        private static Text _testKeyButtonLabel;
        private static Text _keyTestStatus;
        private static volatile bool _testKeyPending;
        private static volatile string _testKeyRequestId;
        private static volatile ProviderTestResult _testKeyResult;
        private static string _testKeyProviderId = string.Empty;
        private static float _testKeyRequestedAt;

        // ---- 「获取可用模型」弹层 ----
        private static RectTransform _catalogPopup;
        private static RectTransform _catalogList;
        private static ScrollRect _catalogScroll;
        private static Text _catalogTitle;
        private static Text _catalogHint;
        private static Button _catalogButton;
        private static Text _catalogButtonLabel;
        private static readonly List<ModelInfo> _catalogModels = new List<ModelInfo>();
        private static readonly List<(RectTransform Row, CanvasGroup Visibility)> CatalogRows = new List<(RectTransform, CanvasGroup)>();
        private static readonly Vector3[] CatalogRowCorners = new Vector3[4];
        private const float CatalogClipTolerance = 0.02f;
        private static string _catalogProviderId = string.Empty;
        private static volatile string _catalogRequestId;
        private static volatile ModelCatalogResult _catalogResult;
        private static volatile bool _catalogPending;
        private static float _catalogRequestedAt;

        // ---- 列表行模板：来自 SettingsPage.prefab，运行期只克隆，不在代码里搭布局 ----
        private static GameObject _providerRowTemplate;
        private static GameObject _modelRowTemplate;
        private static GameObject _catalogRowTemplate;
        private static GameObject _emptyRowTemplate;

        /// <summary>由 Plugin 在 sidecar 客户端就绪后调用。</summary>
        public static void Bind(SidecarClient client)
        {
            _client = client;
            if (_client == null) return;

            // config.state 是在客户端接收线程上回调的；这里只置脏标记，
            // 真正的刷新留给主线程的 Watch()，避免跨线程碰 UnityEngine 对象。
            _client.ConfigChanged += _ => _refreshPending = true;
            // model.catalog / provider.catalog 的响应也在接收线程上；
            // 只解析并存结果，Watch() 主线程再落 UI。
            _client.Received -= OnClientReceived;
            _client.Received += OnClientReceived;
            _refreshPending = true;
        }

        private static int _watchTick;

        /// <summary>设置页是否正在捕获快捷键；HotkeyService 用它让位。</summary>
        public static bool IsCapturingKey => IsSelected() && _keysPage is not null && _keysPage.IsCapturing;

        /// <summary>
        /// 每帧执行（设置窗口打开时才做事）：捕获快捷键、消费异步回执、刷新版本号。
        /// 安装/补页签仍留给 30 帧一次的 Watch。
        /// </summary>
        public static void Tick()
        {
            var view = _view;
            if (view is null || view.Root == null)
            {
                if (view is not null) ReleaseTab();
                return;
            }

            SyncTabPresentation();
            if (_window == null || !_window.active || !_window.gameObject.activeInHierarchy) return;

            var catalogPayload = _toolCatalogPayload;
            if (catalogPayload is not null)
            {
                _toolCatalogPayload = null;
                Plugin.Instance?.ApplyToolCatalogFromSettings(catalogPayload);
            }

            if (IsSelected()) _keysPage?.Tick();
            _sessionsPage?.Tick();
            _toolsPage?.Tick();
            if (++_settingsFrame % 60 == 0)
            {
                view.RefreshVersions();
                view.SetPermissionLevel(Plugin.Instance?.CurrentPermissionLevel ?? Protocol.PermissionLimited);
            }
        }

        private static void OnSectionChanged(string id)
        {
            if (id != SettingsPageView.SectionKeys) _keysPage?.CancelCapture();
            if (id == SettingsPageView.SectionGeneral) _view?.RefreshVersions();
            else if (id == SettingsPageView.SectionSessions) _sessionsPage?.EnsureLoaded();
            else if (id == SettingsPageView.SectionTools) _toolsPage?.EnsureLoaded();
        }

        private static void ResetPages()
        {
            if (_catalogScroll != null) _catalogScroll.onValueChanged.RemoveListener(OnCatalogScroll);
            _catalogScroll = null;
            CatalogRows.Clear();
            _keysPage = null;
            _sessionsPage = null;
            _toolsPage = null;
        }

        /// <summary>
        /// 每帧轮询：只要**设置窗口是打开状态**而我们的页签不在，就补上。
        ///
        /// 这样不依赖"从我们自己的按钮进入"——玩家从 Esc 菜单、主菜单设置进去也能看到"模型"页。
        /// 窗口被销毁重建后也会自动自愈。
        /// </summary>
        public static void Watch()
        {
            if (++_watchTick % 30 != 0) return;   // 每 30 帧检查一次，几乎零开销

            var uiRoot = Game.GameRefs.UiRoot;
            var window = uiRoot != null ? uiRoot.optionWindow : null;
            if (window == null || !window.gameObject.activeInHierarchy) return;

            ConsumeProviderCatalog();
            EnsureProviderCatalog();
            ConsumeCatalogResult();
            ConsumeTestKeyResult();

            if (IsInjectionAlive(window))
            {
                if (_refreshPending)
                {
                    // config.state 由接收线程标记，这里在主线程落回控件
                    _refreshPending = false;
                    RefreshFromConfig();
                }
                return;
            }
            Install(window);
        }

        /// <summary>打开设置窗口并切到"模型"页签。给聊天窗的 setting-wnd-btn 用。</summary>
        public static void Open(UIOptionWindow window)
        {
            if (window == null)
            {
                Plugin.Log.LogWarning("[模型页] 拿不到 UIOptionWindow，无法打开设置。");
                return;
            }

            Install(window);
            if (!SwitchTo(window, _index)) return;
            // 从聊天窗齿轮进入时直达模型分区；普通设置入口保留默认分区。
            _view?.Show(SettingsPageView.SectionModel);
        }

        private static void Install(UIOptionWindow window)
        {
            if (window == null || window == _failedWindow || IsInjectionAlive(window)) return;
            var count = window.tabButtons?.Length ?? 0;
            if (count == 0 || window.tabTweeners == null || window.tabTweeners.Length < count) return;
            var template = window.tabButtons[count - 1];
            var sourcePage = window.tabTweeners[count - 1];
            if (template == null || sourcePage == null) return;

            ReleaseTab();
            try
            {
                ResolveTabController();
                var (index, position) = FindTabSlot((RectTransform)template.transform, count);
                CreateTabButton(window, template, index, position);
                _tabContent = UnityEngine.Object.Instantiate(sourcePage, sourcePage.transform.parent);
                _tabContent.name = "model-tab-content";
                _tabContent.gameObject.SetActive(false);
                for (var i = _tabContent.transform.childCount - 1; i >= 0; i--)
                    DestroyTabObject(_tabContent.transform.GetChild(i));
                BuildPage(_tabContent.transform, window);
                HookApplyButton(window);
                _window = window;
                _index = index;
                Plugin.Log.LogInfo($"[模型页] 已注入独立设置页签，索引 {_index}，保留现有 {count} 个原版数组槽位。");
            }
            catch (Exception ex)
            {
                ReleaseTab();
                _failedWindow = window;
                Plugin.Log.LogWarning("[模型页] 注入失败（已回滚，设置窗口不受影响）：" + ex);
            }
        }

        private static void ResolveTabController()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            _clickTab ??= typeof(UIOptionWindow).GetMethod("OnTabButtonClick", flags, null, new[] { typeof(int) }, null);
            _setTabIndex ??= typeof(UIOptionWindow).GetMethod("SetTabIndex", flags, null, new[] { typeof(int), typeof(bool) }, null);
            if (_clickTab == null || _setTabIndex == null)
                throw new MissingMethodException("找不到原生设置页签切换方法。");
            _readTabIndex ??= AccessTools.FieldRefAccess<UIOptionWindow, int>("tabIndex");
        }

        private static (int Index, Vector2 Position) FindTabSlot(RectTransform template, int firstIndex)
        {
            // 滑块按 160 * index 移动；按钮沿用原版模板相对滑块的偏移。
            var candidate = template.anchoredPosition;
            for (var index = firstIndex; index < firstIndex + 64; index++)
            {
                candidate.x += TabWidth;
                if (!IsTabSlotOccupied(template.parent, candidate)) return (index, candidate);
            }
            throw new InvalidOperationException("原生设置栏没有可用的外部页签槽位。");
        }

        private static void CreateTabButton(UIOptionWindow window, UIButton template, int index, Vector2 position)
        {
            _tabButton = UnityEngine.Object.Instantiate(template, template.transform.parent);
            _tabButton.name = "tab-model-" + index;
            _tabButton.data = index;
            if (_tabButton.button != null) _tabButton.button.onClick = new Button.ButtonClickedEvent();
            ((RectTransform)_tabButton.transform).anchoredPosition = position;
            _tabLabel = _tabButton.GetComponentInChildren<Text>(true);
            if (_tabLabel == null && window.tabTexts != null && window.tabTexts.Length >= window.tabButtons.Length)
            {
                var originalLabel = window.tabTexts[window.tabButtons.Length - 1];
                if (originalLabel != null)
                    _tabLabel = UnityEngine.Object.Instantiate(originalLabel, _tabButton.transform, false);
            }
            if (_tabLabel == null) throw new InvalidOperationException("克隆的页签按钮里找不到 Text。");
            StripLocalizers(_tabLabel.transform);
            _tabLabel.text = Strings.Get("tab.title");
            _tabLabel.color = InactiveTabColor;
            _tabButton.highlighted = false;
            _tabButton.onClick += _ => SwitchTo(window, index);
        }

        internal static void ReleaseTab(bool restoreVanilla = false)
        {
            if (restoreVanilla && IsSelected())
            {
                try { _setTabIndex.Invoke(_window, new object[] { 0, true }); }
                catch (Exception ex) { Plugin.Log.LogWarning($"[模型页] 恢复原版页签失败：{ex.Message}"); }
            }
            EndTabInput();
            if (_applyButton != null) _applyButton.onClick -= OnApplyClicked;
            _applyButton = null;
            DestroyTabObject(_tabButton);
            DestroyTabObject(_tabContent);
            _tabButton = null;
            _tabLabel = null;
            _tabContent = null;
            _window = null;
            _index = -1;
            _view = null;
            ResetPages();
        }

        private static void DestroyTabObject(Component component)
        {
            if (component == null) return;
            component.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(component.gameObject);
        }

        /// <summary>
        /// 摘掉克隆对象上的游戏 `Localizer`（按类型名找，不依赖游戏程序集里的类型名）。
        ///
        /// 模板页签的文字/位置在克隆时已经一并抄过来了，`Localizer.OnEnable`
        /// 再跑一次只会把文案改回模板页签的 `stringKey` 译文：
        /// 设置窗口是 SetActive 开关的，关一次再开就会触发 `OnEnable`，
        /// 那样「模型」页签标题会在第二次打开时变回「按键」之类。
        /// </summary>
        private static void StripLocalizers(Transform root)
        {
            if (root == null) return;
            try
            {
                var components = root.GetComponentsInChildren<Component>(true);
                for (var i = 0; i < components.Length; i++)
                {
                    var component = components[i];
                    if (component == null) continue;
                    if (component.GetType().Name != "Localizer") continue;
                    if (component is Behaviour behaviour) behaviour.enabled = false;
                    UnityEngine.Object.Destroy(component);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[模型页] 摘除 Localizer 失败：" + ex.Message);
            }
        }

        /// <summary>我们注入的那一格是否还在（窗口可能被重建/销毁过）。</summary>
        private static bool IsInjectionAlive(UIOptionWindow window)
        {
            return window != null && window == _window && _index >= 0 && _tabButton != null
                && _tabLabel != null && _tabContent != null && _view?.Root != null;
        }

        private static bool IsTabSlotOccupied(Transform parent, Vector2 candidate)
        {
            if (parent == null) return false;
            for (var i = 0; i < parent.childCount; i++)
            {
                var child = parent.GetChild(i);
                if (child == null || (!child.gameObject.activeSelf && child.name.StartsWith("tab-model-", StringComparison.Ordinal))) continue;
                var button = child.GetComponent<UIButton>();
                if (button == null) button = child.GetComponentInChildren<UIButton>(true);
                if (button == null) continue;
                var rt = button.transform as RectTransform;
                if (rt == null) continue;
                if (Mathf.Abs(rt.anchoredPosition.y - candidate.y) > 12f) continue;
                if (Mathf.Abs(rt.anchoredPosition.x - candidate.x) < TabWidth - 0.5f) return true;
            }
            return false;
        }

        private static bool IsSelected()
        {
            return _window != null && _window.active && _window.gameObject.activeInHierarchy
                && _index >= (_window.tabButtons?.Length ?? int.MaxValue) && _readTabIndex(_window) == _index;
        }

        internal static void SyncTabPresentation()
        {
            if (_tabContent == null || _tabLabel == null || _tabButton == null) return;
            var selected = IsSelected();
            if (_tabContent.gameObject.activeSelf == selected) return;
            _tabButton.highlighted = selected;
            _tabLabel.color = selected ? Color.white : InactiveTabColor;
            if (selected)
            {
                _tabContent.gameObject.SetActive(true);
                _tabContent.Play0To1();
            }
            else
            {
                EndTabInput();
                _tabContent.normalizedTime = 0f;
                _tabContent.gameObject.SetActive(false);
            }
        }

        private static void EndTabInput()
        {
            _keysPage?.CancelCapture();
            _sessionsPage?.CancelRename();
            if (_tabContent == null) return;
            var events = EventSystem.current;
            var selected = events != null ? events.currentSelectedGameObject : null;
            if (selected != null && selected.transform.IsChildOf(_tabContent.transform))
                events.SetSelectedGameObject(null);
        }

        private static bool SwitchTo(UIOptionWindow window, int index)
        {
            if (!IsInjectionAlive(window) || !window.active || index < (window.tabButtons?.Length ?? int.MaxValue)) return false;
            try
            {
                // 保留原版点击的退场回调，并由游戏逐帧推动页签滑块。
                _clickTab.Invoke(window, new object[] { index });
                SyncTabPresentation();
                RefreshFromConfig();
                return IsSelected();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[模型页] 切页签失败：" + ex.Message);
                return false;
            }
        }

        // ---------------------------------------------------------------- 页面

        private static void BuildPage(Transform root, UIOptionWindow window)
        {
            _font = FontProvider.Resolve();

            // 克隆来的内容根可能是"按内容自适应"的小节点，必须铺满页签区域，
            // 否则整页会缩成中间一小条（踩过）。
            var rootRt = root as RectTransform;
            if (rootRt != null)
            {
                rootRt.anchorMin = Vector2.zero;
                rootRt.anchorMax = Vector2.one;
                rootRt.pivot = new Vector2(0.5f, 0.5f);
                rootRt.offsetMin = Vector2.zero;
                rootRt.offsetMax = Vector2.zero;
            }

            // 页面布局全部来自 prefab；这里只绑定控件、接事件。
            var view = SettingsPageView.Create(root, _font);
            ResetPages();
            _view = view;
            SettingsPageView.DataDirProvider = () => Plugin.Instance?.DataDir ?? SidecarLauncher.DefaultDataDir();
            view.PermissionSelected += level => Plugin.Instance?.ApplyPermissionLevelFromSettings(level);
            view.SectionChanged += OnSectionChanged;
            _keysPage = new SettingsKeysPage(view);
            _sessionsPage = new SettingsSessionsPage(view);
            _toolsPage = new SettingsToolsPage(view);
            view.Show(SettingsPageView.InitialSection);
            view.SetPermissionLevel(Plugin.Instance?.CurrentPermissionLevel ?? Protocol.PermissionLimited);
            _providerList = view.ProviderList;
            _modelList = view.ModelList;
            _editorTitle = view.EditorTitle;
            _keyDot = view.KeyDot;
            _modelCount = view.ModelCount;
            _editorHint = view.EditorHint;
            _apiKeyField = view.ApiKeyField;
            _baseUrlField = view.BaseUrlField;
            _addProviderField = view.AddProviderField;
            _addModelField = view.AddModelField;
            _hint = view.Hint;
            _keyTestStatus = view.KeyTestStatus;
            _testKeyButton = view.TestKeyButton;
            _testKeyButtonLabel = view.TestKeyLabel;
            _catalogPopup = view.CatalogPopup;
            _catalogList = view.CatalogList;
            var catalogScroll = _catalogList.GetComponentInParent<ScrollRect>(includeInactive: true);
            _catalogScroll = catalogScroll != null && catalogScroll.content == _catalogList ? catalogScroll : null;
            _catalogTitle = view.CatalogTitle;
            _catalogHint = view.CatalogHint;
            _catalogButton = view.CatalogButton;
            _catalogButtonLabel = view.CatalogLabel;
            _providerRowTemplate = view.ProviderRowTemplate;
            _modelRowTemplate = view.ModelRowTemplate;
            _catalogRowTemplate = view.CatalogRowTemplate;
            _emptyRowTemplate = view.EmptyRowTemplate;
            _addProviderField.text = DefaultProvider;

            _apiKeyField.onValueChanged.AddListener(OnApiKeyChanged);
            _baseUrlField.onValueChanged.AddListener(OnBaseUrlChanged);
            _testKeyButton.onClick.AddListener(OnTestKey);
            _catalogButton.onClick.AddListener(OnFetchModels);
            if (_catalogScroll != null)
            {
                _catalogScroll.onValueChanged.AddListener(OnCatalogScroll);
                if (_catalogScroll.verticalScrollbar != null && _catalogRowTemplate.GetComponent<CanvasGroup>() != null)
                    Plugin.Log.LogInfo("[模型页] 可用模型弹窗已绑定竖向滚动条与行裁切。");
            }
            view.AddProviderButton.onClick.AddListener(OnAddProvider);
            view.AddModelButton.onClick.AddListener(OnAddModel);
            view.DeleteProviderButton.onClick.AddListener(OnDeleteProvider);
            view.CatalogCloseButton.onClick.AddListener(() =>
            {
                if (_catalogPopup != null) _catalogPopup.gameObject.SetActive(false);
            });

            _presetCombo = CreatePresetCombo(window, view.PresetHost);
            EnsureProviderCatalog();

            RefreshFromConfig(force: true);
            LogTextDiagnostics("密钥输入框", _apiKeyField != null ? _apiKeyField.textComponent : null);
        }

        /// <summary>克隆原生设置页的下拉框，用于「预设供应商」。</summary>
        private static UIComboBox CreatePresetCombo(UIOptionWindow window, RectTransform host)
        {
            UIComboBox template = window != null ? window.languageComp : null;
            if (template == null && window != null) template = window.resolutionComp;
            if (template == null && window != null) template = window.displayModeComp;
            if (template == null || host == null)
            {
                Plugin.Log.LogWarning("[模型页] 找不到原生下拉框模板或宿主节点，预设供应商只能用 ID 输入。");
                return null;
            }

            GameObject go = null;
            try
            {
                // host 来自 prefab：原生 UIComboBox 初始化时可能把自己的父节点
                // SetAsLastSibling，让它只能动 host，不会把「预设供应商」整行挪到
                // 「供应商 ID」下面。
                go = UnityEngine.Object.Instantiate(template.gameObject, host, false);
                go.name = "provider-preset-combo";
                go.SetActive(true);
                var combo = go.GetComponent<UIComboBox>();
                if (combo == null)
                {
                    UnityEngine.Object.Destroy(go);
                    return null;
                }

                var rt = go.transform as RectTransform;
                if (rt != null)
                {
                    rt.anchorMin = new Vector2(0f, 0f);
                    rt.anchorMax = new Vector2(1f, 1f);
                    rt.offsetMin = Vector2.zero;
                    rt.offsetMax = Vector2.zero;
                }
                var le = go.GetComponent<LayoutElement>() ?? go.AddComponent<LayoutElement>();
                le.preferredHeight = 26f;
                le.flexibleWidth = 1f;

                combo.translated = true;
                FillPresetCombo(combo);
                combo.UpdateItems();
                combo.itemIndex = 0;   // 「自定义…」；随后 RefreshEditor 会按当前供应商对齐
                combo.onItemIndexChange.AddListener(OnPresetChanged);

                if (_font != null)
                {
                    foreach (var text in go.GetComponentsInChildren<Text>(true))
                        text.font = _font;
                }

                // 预设下拉框在供应商栏底部：列表向下会伸到「恢复本页设置」按钮下面，
                // 改成从下拉框上沿向上展开。
                var comboRt = go.transform as RectTransform;
                var dropDown = go.transform.Find("Dropdown List ScrollBox") as RectTransform;
                if (comboRt != null && dropDown != null)
                {
                    dropDown.anchorMin = new Vector2(0f, 0f);
                    dropDown.anchorMax = new Vector2(1f, 0f);
                    dropDown.pivot = new Vector2(0.5f, 0f);
                    dropDown.sizeDelta = new Vector2(0f, 150f);
                    dropDown.anchoredPosition = new Vector2(0f, 26f);
                }
                return combo;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[模型页] 创建预设供应商下拉框失败：" + ex.Message);
                if (go != null) UnityEngine.Object.Destroy(go);
                return null;
            }
        }

        /// <summary>重建下拉项：「自定义…」固定第一，其余按 pi 目录顺序。</summary>
        private static void FillPresetCombo(UIComboBox combo)
        {
            if (combo == null) return;

            combo.Items.Clear();
            combo.ItemsData.Clear();
            combo.Items.Add(Strings.Get("model.provider.custom"));
            combo.ItemsData.Add(CustomPresetData);
            for (var i = 0; i < _presetProviders.Count; i++)
            {
                combo.Items.Add(_presetProviders[i].Name);
                combo.ItemsData.Add(i);
            }
        }

        private static void OnPresetChanged()
        {
            if (_suppressPresetEvent || _presetCombo == null) return;
            var index = _presetCombo.itemIndex;
            if (index < 0 || index >= _presetCombo.Items.Count) return;

            var data = index < _presetCombo.ItemsData.Count ? _presetCombo.ItemsData[index] : CustomPresetData;
            if (data == CustomPresetData || data < 0 || data >= _presetProviders.Count)
            {
                // 自定义：清掉目录带出来的 ID，把焦点交给下面的输入框等玩家自己填。
                if (_addProviderField != null)
                {
                    _addProviderField.text = string.Empty;
                    _addProviderField.ActivateInputField();
                }
                SetEditorHint(Strings.Get("model.provider.custom_hint"), false);
                return;
            }

            var id = _presetProviders[data].Id;
            if (_addProviderField != null) _addProviderField.text = id;
            var existing = _providers.Find((p) => p.Id == id);
            if (existing != null)
            {
                SelectProvider(id);
                SetEditorHint(Strings.Get("model.provider.exists", existing.Name), false);
            }
            else
            {
                SetEditorHint(Strings.Get("model.provider.picked", _presetProviders[data].Name), false);
            }
        }

        private static void OnFetchModels()
        {
            if (_catalogPending) return;
            var draft = SelectedDraft;
            if (draft == null) return;

            if (_client == null || _client.State != ConnectionState.Ready)
            {
                SetEditorHint(Strings.Get("model.catalog.offline"), true);
                return;
            }
            if (!IsKnownProvider(draft.Id) && string.IsNullOrEmpty((draft.BaseUrl ?? string.Empty).Trim()))
            {
                SetEditorHint(Strings.Get("model.catalog.need_base_url"), true);
                return;
            }

            var requestId = _client.SendModelCatalog(
                draft.Id,
                string.IsNullOrEmpty(draft.BaseUrl) ? null : draft.BaseUrl.Trim(),
                string.IsNullOrEmpty(draft.ApiKey) ? null : draft.ApiKey.Trim());
            if (string.IsNullOrEmpty(requestId))
            {
                SetEditorHint(Strings.Get("model.catalog.not_ready"), true);
                return;
            }

            _catalogProviderId = draft.Id;
            _catalogRequestId = requestId;
            _catalogResult = null;
            _catalogPending = true;
            _catalogRequestedAt = Time.realtimeSinceStartup;
            SetCatalogButtonBusy(true);
            SetEditorHint(Strings.Get("model.catalog.loading", draft.Name), false);
        }

        /// <summary>接收线程：只解析并存结果，绝不碰 UnityEngine 对象。</summary>
        private static void OnClientReceived(string type, JsonValue payload, string replyTo)
        {
            // A.14：ready / tools.state 都带回完整工具目录与开关；只解析，落 UI 留给 Tick。
            if (type == Protocol.Ready || type == Protocol.ToolsState)
            {
                var state = type == Protocol.ToolsState ? ToolsStateInfo.Parse(payload) : null;
                var catalog = new List<ToolCatalogEntryInfo>();
                var disabled = new List<string>();
                ToolCatalogEntryInfo.ParseList(payload["toolCatalog"], catalog);
                var disabledArray = type == Protocol.ToolsState
                    ? payload["disabled"]
                    : payload["config"]["disabledTools"];
                if (disabledArray is not null && disabledArray.IsArray)
                {
                    foreach (var item in disabledArray.Items)
                    {
                        var name = item.AsString(null);
                        if (!string.IsNullOrEmpty(name)) disabled.Add(name);
                    }
                }
                _toolsCatalogResult = catalog;
                _disabledTools = disabled;
                _toolsDirty = true;
                if (state is not null)
                {
                    _toolsStateResult = state;
                    _toolCatalogPayload = payload;
                }
                return;
            }
            if (type == Protocol.ConversationsIndexed && replyTo == _conversationsIndexRequestId)
            {
                _conversationsIndexResult = ConversationsIndexedInfo.Parse(payload);
                return;
            }
            if (type == Protocol.ConversationsExported && replyTo == _conversationExportRequestId)
            {
                _conversationExportResult = ConversationsExportedInfo.Parse(payload);
                return;
            }
            if (type == Protocol.ConversationRenamed && replyTo == _conversationRenameRequestId)
            {
                var info = ConversationEventInfo.Parse(payload);
                if (info.Ok) _conversationsDirty = true;
                else _conversationActionError = info.Error ?? "rename_failed";
                return;
            }
            if (type == Protocol.ConversationDeleted && replyTo == _conversationDeleteRequestId)
            {
                var info = ConversationEventInfo.Parse(payload);
                if (info.Ok) _conversationsDirty = true;
                else _conversationActionError = info.Error ?? "delete_failed";
                return;
            }
            if (type == Protocol.Error)
            {
                var code = payload["code"].AsString("");
                if (replyTo == _conversationRenameRequestId || replyTo == _conversationDeleteRequestId)
                    _conversationActionError = code;
                return;
            }
            if (type == Protocol.ModelCatalog)
            {
                if (string.IsNullOrEmpty(replyTo) || replyTo != _catalogRequestId) return;
                _catalogResult = ModelCatalogResult.Parse(payload);
                _catalogPending = false;
                return;
            }
            if (type == Protocol.ProviderCatalog)
            {
                if (string.IsNullOrEmpty(replyTo) || replyTo != _providerCatalogRequestId) return;
                _providerCatalogResult = ProviderCatalogResult.Parse(payload);
                _providerCatalogPending = false;
                return;
            }
            if (type == Protocol.ProviderTest)
            {
                if (string.IsNullOrEmpty(replyTo) || replyTo != _testKeyRequestId) return;
                _testKeyResult = ProviderTestResult.Parse(payload);
                _testKeyPending = false;
            }
        }

        // ---------------------------------------------------------------- A.14 设定页数据

        public static IReadOnlyList<ToolCatalogEntryInfo> CurrentToolCatalog => _toolsCatalogResult ?? _toolCatalog;

        public static IReadOnlyList<string> CurrentDisabledTools => _disabledTools;

        public static bool TakeToolsDirty()
        {
            if (!_toolsDirty) return false;
            _toolsDirty = false;
            if (_toolsCatalogResult is not null) _toolCatalog = _toolsCatalogResult;
            _toolsCatalogResult = null;
            return true;
        }

        public static ToolsStateInfo TakeToolsStateResult()
        {
            var result = _toolsStateResult;
            _toolsStateResult = null;
            return result;
        }

        public static bool RequestToolsSet(IEnumerable<string> disabled)
        {
            if (_client == null || _client.State != ConnectionState.Ready) return false;
            var list = new List<string>();
            if (disabled is not null)
            {
                foreach (var name in disabled)
                {
                    if (!string.IsNullOrEmpty(name)) list.Add(name);
                }
            }
            var id = _client.SendToolsSet(list);
            if (string.IsNullOrEmpty(id)) return false;
            _toolsSetRequestId = id;
            return true;
        }

        public static bool RequestConversationsIndex()
        {
            if (_client == null || _client.State != ConnectionState.Ready) return false;
            var id = _client.SendConversationsIndex();
            if (string.IsNullOrEmpty(id)) return false;
            _conversationsIndexRequestId = id;
            return true;
        }

        public static ConversationsIndexedInfo TakeConversationsIndexResult()
        {
            var result = _conversationsIndexResult;
            _conversationsIndexResult = null;
            return result;
        }

        public static bool TakeConversationsDirty()
        {
            if (!_conversationsDirty) return false;
            _conversationsDirty = false;
            return true;
        }

        public static bool RequestConversationExport(string saveKey, string conversationId)
        {
            if (_client == null || _client.State != ConnectionState.Ready) return false;
            var id = _client.SendConversationsExport(saveKey, conversationId);
            if (string.IsNullOrEmpty(id)) return false;
            _conversationExportRequestId = id;
            return true;
        }

        public static ConversationsExportedInfo TakeConversationExportResult()
        {
            var result = _conversationExportResult;
            _conversationExportResult = null;
            return result;
        }

        public static bool RequestConversationRename(string saveKey, string conversationId, string title)
        {
            if (_client == null || _client.State != ConnectionState.Ready) return false;
            var id = _client.SendConversationRename(conversationId, title, saveKey);
            if (string.IsNullOrEmpty(id)) return false;
            _conversationRenameRequestId = id;
            return true;
        }

        public static bool RequestConversationDelete(string saveKey, string conversationId)
        {
            if (_client == null || _client.State != ConnectionState.Ready) return false;
            var id = _client.SendConversationDelete(conversationId, saveKey);
            if (string.IsNullOrEmpty(id)) return false;
            _conversationDeleteRequestId = id;
            return true;
        }

        public static string TakeConversationActionError()
        {
            var error = _conversationActionError;
            _conversationActionError = null;
            return error;
        }

        /// <summary>主线程（Watch）：拉一次 pi 内置目录的供应商列表（只读、不联网）。</summary>
        private static void EnsureProviderCatalog()
        {
            if (_providerCatalogLoaded || _providerCatalogPending) return;
            if (_client == null || _client.State != ConnectionState.Ready) return;

            var requestId = _client.SendProviderCatalog();
            if (string.IsNullOrEmpty(requestId)) return;
            _providerCatalogRequestId = requestId;
            _providerCatalogPending = true;
        }

        /// <summary>主线程（Watch）：把后台拿到的供应商目录落到下拉框。</summary>
        private static void ConsumeProviderCatalog()
        {
            var result = _providerCatalogResult;
            if (result == null) return;
            _providerCatalogResult = null;
            _providerCatalogPending = false;
            _providerCatalogLoaded = true;
            _presetProviders.Clear();
            _presetProviders.AddRange(result.Providers);
            RebuildPresetCombo();
        }

        /// <summary>按当前目录重建下拉项；选中项按当前供应商对齐（目录里没有则停在「自定义…」）。</summary>
        private static void RebuildPresetCombo()
        {
            if (_presetCombo == null) return;
            _suppressPresetEvent = true;
            try
            {
                FillPresetCombo(_presetCombo);
                _presetCombo.UpdateItems();
                var draft = SelectedDraft;
                _presetCombo.itemIndex = PresetComboIndex(draft != null ? draft.Id : null);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[模型页] 刷新预设供应商下拉框失败：" + ex.Message);
            }
            finally
            {
                _suppressPresetEvent = false;
            }
        }

        /// <summary>供应商 id → 下拉框下标（目录项整体后移一位；未知 / 空 = 0「自定义…」）。</summary>
        private static int PresetComboIndex(string id)
        {
            var presetIndex = IndexOfPreset(id);
            return presetIndex >= 0 ? presetIndex + 1 : 0;
        }

        private static int IndexOfPreset(string id)
        {
            if (string.IsNullOrEmpty(id)) return -1;
            for (var i = 0; i < _presetProviders.Count; i++)
            {
                if (string.Equals(_presetProviders[i].Id, id, StringComparison.Ordinal)) return i;
            }
            return -1;
        }

        /// <summary>主线程（Watch）：把后台拿到的目录落到弹层。</summary>
        private static void ConsumeCatalogResult()
        {
            if (_catalogPending && Time.realtimeSinceStartup - _catalogRequestedAt > 20f)
            {
                _catalogPending = false;
                SetCatalogButtonBusy(false);
                SetEditorHint(Strings.Get("model.catalog.timeout"), true);
                return;
            }

            var result = _catalogResult;
            if (result == null) return;
            _catalogResult = null;
            SetCatalogButtonBusy(false);

            // 请求期间玩家可能切了供应商：切回请求的那一个，避免结果落到错误的卡片。
            if (SelectedDraft == null || SelectedDraft.Id != _catalogProviderId)
            {
                var draft = _providers.Find((p) => p.Id == _catalogProviderId);
                if (draft == null) return;
                SelectProvider(draft.Id);
            }

            ShowCatalog(result);
            if (!string.IsNullOrEmpty(result.Error))
            {
                // 有些中转的 /models 不可用（404/限流/挂住），但聊天接口正常；
                // 提示玩家可以直接手填模型 ID，不要卡在弹层里。
                SetEditorHint(Strings.Get("model.catalog.failed", result.Error), true);
            }
            else
            {
                var fixedBase = ApplyResolvedBaseUrl(result.ResolvedBaseUrl);
                SetEditorHint(
                    fixedBase != null
                        ? Strings.Get("model.catalog.done_base_url", result.Models.Count, fixedBase)
                        : Strings.Get("model.catalog.done", result.Models.Count),
                    false);
            }
        }

        private static void OnTestKey()
        {
            if (_testKeyPending) return;
            var draft = SelectedDraft;
            if (draft == null) return;

            if (_client == null || _client.State != ConnectionState.Ready)
            {
                SetKeyTestStatus(Strings.Get("model.test.offline"), true);
                return;
            }
            if (string.IsNullOrEmpty(draft.ApiKey) && !draft.HasKey)
            {
                SetKeyTestStatus(Strings.Get("model.test.need_key"), true);
                return;
            }
            if (!IsKnownProvider(draft.Id) && string.IsNullOrEmpty((draft.BaseUrl ?? string.Empty).Trim()))
            {
                SetKeyTestStatus(Strings.Get("model.test.need_base_url"), true);
                return;
            }

            var requestId = _client.SendProviderTest(
                draft.Id,
                string.IsNullOrEmpty(draft.BaseUrl) ? null : draft.BaseUrl.Trim(),
                string.IsNullOrEmpty(draft.ApiKey) ? null : draft.ApiKey.Trim());
            if (string.IsNullOrEmpty(requestId))
            {
                SetKeyTestStatus(Strings.Get("model.test.not_ready"), true);
                return;
            }

            _testKeyProviderId = draft.Id;
            _testKeyRequestId = requestId;
            _testKeyResult = null;
            _testKeyPending = true;
            _testKeyRequestedAt = Time.realtimeSinceStartup;
            SetTestButtonBusy(true);
            SetKeyTestStatus(Strings.Get("model.test.loading"), false);
        }

        private static void ConsumeTestKeyResult()
        {
            if (_testKeyPending && Time.realtimeSinceStartup - _testKeyRequestedAt > 20f)
            {
                _testKeyPending = false;
                SetTestButtonBusy(false);
                SetKeyTestStatus(Strings.Get("model.test.timeout"), true);
                return;
            }

            var result = _testKeyResult;
            if (result == null) return;
            _testKeyResult = null;
            SetTestButtonBusy(false);

            if (SelectedDraft == null || SelectedDraft.Id != _testKeyProviderId)
            {
                var draft = _providers.Find((p) => p.Id == _testKeyProviderId);
                if (draft == null) return;
                SelectProvider(draft.Id);
            }

            if (result.Ok)
            {
                ApplyResolvedBaseUrl(result.ResolvedBaseUrl);
                SetKeyTestStatus(Strings.Get("model.test.ok", Mathf.Max(0, result.LatencyMs)), false);
                if (_keyDot != null) _keyDot.color = KeyOkColor;
            }
            else
            {
                SetKeyTestStatus(string.IsNullOrEmpty(result.Message) ? Strings.Get("model.test.failed") : result.Message, true);
                if (_keyDot != null) _keyDot.color = KeyMissingColor;
            }
        }

        /// <summary>
        /// 把 sidecar 带回的「聊天可用地址」写回草稿与输入框。
        ///
        /// 探测地址和聊天地址并不总是同一个：OpenAI 兼容端点可能缺 `/v1`，
        /// Anthropic 的 SDK 自己会补 `/v1/messages`（base 不能带 `/v1`），
        /// Gemini 适配器则要求 base 里带 `/v1beta`。不补全就会出现
        /// 「检测通过、发消息 404」。返回补全后的地址；无变化时返回 null。
        /// </summary>
        private static string ApplyResolvedBaseUrl(string resolved)
        {
            if (string.IsNullOrEmpty(resolved)) return null;
            var draft = SelectedDraft;
            if (draft == null) return null;
            // 玩家正在编辑地址时不要抢输入框；等他自己改完或重新检测。
            if (_baseUrlField != null && _baseUrlField.isFocused) return null;

            var current = (draft.BaseUrl ?? string.Empty).Trim();
            if (string.Equals(current.TrimEnd('/'), resolved.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                return null;

            draft.BaseUrl = resolved;
            _dirty = true;
            if (_baseUrlField != null)
            {
                _suppressFieldEvents = true;
                try { _baseUrlField.text = resolved; }
                finally { _suppressFieldEvents = false; }
            }
            return resolved;
        }

        private static void SetTestButtonBusy(bool busy)
        {
            if (_testKeyButton != null) _testKeyButton.interactable = !busy;
            if (_testKeyButtonLabel != null)
                _testKeyButtonLabel.text = busy ? Strings.Get("model.test.busy") : Strings.Get("model.test.button");
        }

        private static void SetKeyTestStatus(string text, bool warn)
        {
            if (_keyTestStatus == null) return;
            _keyTestStatus.text = text ?? string.Empty;
            _keyTestStatus.color = warn ? HintWarnColor : HintOkColor;
        }

        private static void SetCatalogButtonBusy(bool busy)
        {
            if (_catalogButton != null) _catalogButton.interactable = !busy;
            if (_catalogButtonLabel != null)
                _catalogButtonLabel.text = busy ? Strings.Get("model.catalog.busy") : Strings.Get("model.catalog.button");
        }

        private static void ShowCatalog(ModelCatalogResult result)
        {
            if (_catalogPopup == null || result == null) return;

            _catalogModels.Clear();
            foreach (var model in result.Models)
                if (model != null && !string.IsNullOrEmpty(model.Id)) _catalogModels.Add(model);

            var draft = _providers.Find((p) => p.Id == _catalogProviderId) ?? SelectedDraft;
            _catalogTitle.text = Strings.Get("model.catalog.title_with",
                draft != null ? draft.Name : (result.Provider ?? string.Empty));
            _catalogPopup.gameObject.SetActive(true);
            _catalogPopup.SetAsLastSibling();

            if (!string.IsNullOrEmpty(result.Error))
            {
                CatalogRows.Clear();
                ClearChildren(_catalogList);
                _catalogHint.text = result.Error;
                _catalogHint.color = HintWarnColor;
                RestoreCatalogScroll(1f);
                return;
            }

            _catalogHint.color = HintColor;
            _catalogHint.text = _catalogModels.Count == 0
                ? Strings.Get("model.catalog.empty_hint")
                : Strings.Get("model.catalog.count_hint", _catalogModels.Count);
            RebuildCatalogRows();
        }

        private static void RebuildCatalogRows(bool keepScroll = false)
        {
            if (_catalogList == null) return;
            var position = keepScroll && _catalogScroll != null ? _catalogScroll.verticalNormalizedPosition : 1f;
            CatalogRows.Clear();
            ClearChildren(_catalogList);
            var draft = _providers.Find((p) => p.Id == _catalogProviderId) ?? SelectedDraft;

            if (_catalogModels.Count == 0)
            {
                EmptyRow(_catalogList, "model.catalog.empty");
                RestoreCatalogScroll(position);
                return;
            }

            foreach (var model in _catalogModels)
            {
                var item = model;
                var row = InstantiateRow(_catalogRowTemplate, _catalogList, "catalog-row");
                if (row == null) break;
                var visibility = row.GetComponent<CanvasGroup>();
                if (visibility != null) CatalogRows.Add((row, visibility));

                var label = row.Find("label").GetComponent<Text>();
                label.text = string.IsNullOrEmpty(item.Name) || item.Name == item.Id
                    ? item.Id
                    : item.Name + "  ·  " + item.Id;

                var exists = draft != null && draft.Models.Exists((m) => m.Id == item.Id);
                var added = row.Find("added");
                added.gameObject.SetActive(exists);
                if (exists) added.GetComponent<Text>().text = Strings.Get("model.catalog.added");

                var addButton = row.Find("add-button");
                addButton.gameObject.SetActive(!exists);
                if (!exists)
                {
                    addButton.Find("label").GetComponent<Text>().text = Strings.Get("model.catalog.add");
                    addButton.GetComponent<Button>().onClick.AddListener(() => AddCatalogModel(item));
                }
            }
            RestoreCatalogScroll(position);
        }

        private static void RestoreCatalogScroll(float position)
        {
            if (_catalogScroll == null || _catalogScroll.viewport == null) return;
            Canvas.ForceUpdateCanvases();
            _catalogScroll.StopMovement();
            _catalogScroll.verticalNormalizedPosition = Mathf.Clamp01(position);
            OnCatalogScroll(Vector2.zero);
        }

        private static void OnCatalogScroll(Vector2 _)
        {
            var viewport = _catalogScroll != null ? _catalogScroll.viewport : null;
            if (viewport == null) return;
            var visibleRect = viewport.rect;
            // 游戏文字材质在该弹窗里会越过遮罩，所以把越界动态行整行隐藏，保留它的布局高度。
            foreach (var (row, visibility) in CatalogRows)
            {
                if (row == null || visibility == null) continue;
                row.GetWorldCorners(CatalogRowCorners);
                var bottom = viewport.InverseTransformPoint(CatalogRowCorners[0]).y;
                var top = viewport.InverseTransformPoint(CatalogRowCorners[1]).y;
                var visible = bottom >= visibleRect.yMin - CatalogClipTolerance && top <= visibleRect.yMax + CatalogClipTolerance;
                if (visibility.blocksRaycasts == visible) continue;
                visibility.alpha = visible ? 1f : 0f;
                visibility.blocksRaycasts = visible;
                visibility.interactable = visible;
            }
        }

        private static void AddCatalogModel(ModelInfo model)
        {
            if (model == null || string.IsNullOrEmpty(model.Id)) return;
            var draft = _providers.Find((p) => p.Id == _catalogProviderId) ?? SelectedDraft;
            if (draft == null) return;
            if (draft.Models.Exists((m) => m.Id == model.Id)) return;

            draft.Models.Add(new ModelDraft { Id = model.Id, Name = model.Name });
            _dirty = true;
            RebuildProviderList();
            if (SelectedDraft != null && SelectedDraft.Id == draft.Id) RebuildModelList();
            RebuildCatalogRows(keepScroll: true);
            SetEditorHint(Strings.Get("model.catalog.model_added",
                string.IsNullOrEmpty(model.Name) ? model.Id : model.Name), false);
        }

        private static void ClearChildren(RectTransform parent)
        {
            if (parent == null) return;
            for (var i = parent.childCount - 1; i >= 0; i--)
            {
                var child = parent.GetChild(i).gameObject;
                child.SetActive(false);
                UnityEngine.Object.Destroy(child);
            }
        }

        /// <summary>从 prefab 里的行模板克隆一行；模板缺失时记日志并返回 null。</summary>
        private static RectTransform InstantiateRow(GameObject template, RectTransform parent, string name)
        {
            if (template == null || parent == null)
            {
                Plugin.Log.LogWarning("[模型页] 列表行模板或容器缺失，跳过一行。");
                return null;
            }

            var go = UnityEngine.Object.Instantiate(template, parent, false);
            go.name = name;
            go.SetActive(true);
            return (RectTransform)go.transform;
        }

        private static void EmptyRow(RectTransform parent, string textKey)
        {
            var row = InstantiateRow(_emptyRowTemplate, parent, "empty-row");
            if (row == null) return;
            row.GetComponent<Text>().text = Strings.Get(textKey);
        }

        private static void LogTextDiagnostics(string name, Text text)
        {
            if (text == null)
            {
                Plugin.Log.LogWarning($"[模型页] {name} 的 Text = null");
                return;
            }

            try
            {
                Plugin.Log.LogDebug(
                    $"[模型页] {name}：font={(text.font != null ? text.font.name : "null")} " +
                    $"size={text.fontSize} color={ColorUtility.ToHtmlStringRGBA(text.color)} " +
                    $"mat={(text.material != null ? text.material.name : "null")} " +
                    $"tex={(text.mainTexture != null ? text.mainTexture.name : "null")} " +
                    $"meshGen={text.useMeshGenerator} " +
                    $"preferred={text.preferredWidth:0}x{text.preferredHeight:0} " +
                    $"rect={text.rectTransform.rect.width:0}x{text.rectTransform.rect.height:0} " +
                    $"enabled={text.enabled} active={text.gameObject.activeInHierarchy}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[模型页] {name} 诊断失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 把「模型」页的保存挂到游戏原生的「应用设置」按钮上——
        /// 玩家点一次应用，游戏选项和我们的配置一起生效，不需要第二个按钮。
        /// </summary>
        private static void HookApplyButton(UIOptionWindow window)
        {
            _applyButton = window.applyButton;
            if (_applyButton == null) throw new InvalidOperationException("找不到原生「应用设置」按钮。");
            _applyButton.onClick += OnApplyClicked;
        }

        private static void OnApplyClicked(int _) => Save();

        // ---------------------------------------------------------------- 数据

        private static ProviderDraft SelectedDraft
        {
            get
            {
                for (var i = 0; i < _providers.Count; i++)
                    if (_providers[i].Id == _selectedProvider) return _providers[i];
                return _providers.Count > 0 ? _providers[0] : null;
            }
        }

        private static void RefreshFromConfig(bool force = false)
        {
            _refreshPending = false;

            var cfg = _client != null ? _client.Config : null;
            if (cfg == null)
            {
                if (_providers.Count == 0) SeedDefaults();
                SetHint(Strings.Get("model.status.offline"), false);
                RebuildAll();
                return;
            }

            // 玩家正在改草稿时不覆盖；点「应用设置」后 config.state 回来再刷新。
            if (_dirty && !force) return;

            _providers.Clear();
            _removed.Clear();

            foreach (var provider in cfg.Providers)
            {
                if (provider == null || string.IsNullOrEmpty(provider.Id)) continue;
                var draft = new ProviderDraft
                {
                    Id = provider.Id,
                    Name = string.IsNullOrEmpty(provider.Name) ? provider.Id : provider.Name,
                    HasKey = provider.HasKey,
                    BaseUrl = provider.BaseUrl ?? string.Empty,
                    IsActive = provider.Id == cfg.Provider,
                };
                foreach (var model in provider.Models)
                {
                    if (model == null || string.IsNullOrEmpty(model.Id)) continue;
                    draft.Models.Add(new ModelDraft
                    {
                        Id = model.Id,
                        Name = string.IsNullOrEmpty(model.Name) ? model.Id : model.Name,
                    });
                }
                _providers.Add(draft);
            }

            // 老服务端 / 异常空列表：至少给一条可编辑的。
            if (_providers.Count == 0 && !string.IsNullOrEmpty(cfg.Provider))
            {
                var draft = new ProviderDraft
                {
                    Id = cfg.Provider,
                    Name = DisplayName(cfg.Provider),
                    HasKey = cfg.IsReady,
                    IsActive = true,
                };
                if (!string.IsNullOrEmpty(cfg.Model))
                    draft.Models.Add(new ModelDraft { Id = cfg.Model, Name = cfg.Model });
                _providers.Add(draft);
            }
            if (_providers.Count == 0) SeedDefaults();

            _activeProvider = cfg.Provider ?? string.Empty;
            _activeModel = cfg.Model ?? string.Empty;

            var keep = false;
            foreach (var provider in _providers)
                if (provider.Id == _selectedProvider) keep = true;
            if (!keep)
            {
                _selectedProvider = _providers[0].Id;
                foreach (var provider in _providers)
                    if (provider.Id == _activeProvider) _selectedProvider = provider.Id;
            }

            _dirty = false;
            _suppressFieldEvents = true;
            try { if (_apiKeyField != null) _apiKeyField.text = string.Empty; }
            finally { _suppressFieldEvents = false; }
            RebuildAll();

            var hint = cfg.IsReady
                ? Strings.Get("model.status.ready", _providers.Count)
                : (string.IsNullOrEmpty(cfg.Message) ? Strings.Get("model.status.need_key") : cfg.Message);
            SetHint(hint, cfg.IsReady);
        }

        private static void RebuildAll()
        {
            if (_providers.Count == 0) SeedDefaults();
            RebuildProviderList();
            RebuildModelList();
            RefreshEditor(resetInputs: true);
        }

        private static void RebuildProviderList()
        {
            ClearChildren(_providerList);
            if (_providers.Count == 0)
            {
                EmptyRow(_providerList, "model.provider.empty");
                return;
            }

            foreach (var provider in _providers)
            {
                var draft = provider;
                var selected = draft.Id == _selectedProvider;
                var row = InstantiateRow(_providerRowTemplate, _providerList, "provider-" + draft.Id);
                if (row == null) return;

                row.GetComponent<Image>().color = selected ? RowSelectedColor : RowBgColor;
                row.GetComponent<Button>().onClick.AddListener(() => SelectProvider(draft.Id));

                var keyed = draft.HasKey || !string.IsNullOrEmpty(draft.ApiKey);
                row.Find("key-dot").GetComponent<Image>().color = keyed ? KeyOkColor : KeyMissingColor;

                var name = row.Find("name").GetComponent<Text>();
                name.text = draft.Name;
                name.color = selected ? Color.white : LabelColor;

                row.Find("count").GetComponent<Text>().text = draft.Models.Count.ToString();
            }
        }

        private static void RebuildModelList()
        {
            ClearChildren(_modelList);
            var draft = SelectedDraft;
            if (draft == null)
            {
                EmptyRow(_modelList, "model.provider.missing");
                return;
            }

            if (draft.Models.Count == 0) EmptyRow(_modelList, "model.empty");

            foreach (var model in draft.Models)
            {
                var item = model;
                var active = draft.Id == _activeProvider && item.Id == _activeModel;
                var row = InstantiateRow(_modelRowTemplate, _modelList, "model-" + item.Id);
                if (row == null) return;

                row.GetComponent<Image>().color = active ? RowSelectedColor : RowBgColor;
                row.GetComponent<Button>().onClick.AddListener(() => SetActiveModel(draft.Id, item.Id));

                var name = row.Find("name").GetComponent<Text>();
                name.text = item.Name;
                name.color = active ? Color.white : LabelColor;

                var badge = row.Find("badge");
                badge.gameObject.SetActive(active);
                if (active) badge.GetComponent<Text>().text = Strings.Get("model.current");

                row.Find("delete-button").GetComponent<Button>()
                    .onClick.AddListener(() => RemoveModel(draft.Id, item.Id));
            }

            if (_modelCount != null)
                _modelCount.text = Strings.Get("model.count", draft.Models.Count);
        }

        private static void RefreshEditor(bool resetInputs)
        {
            var draft = SelectedDraft;
            var has = draft != null;

            if (_editorTitle != null)
                _editorTitle.text = has ? draft.Name : Strings.Get("model.provider.none");

            if (_presetCombo != null)
            {
                // 目录里没有的自定义供应商停在「自定义…」，ID 由下方输入框自己维护。
                _suppressPresetEvent = true;
                try { _presetCombo.itemIndex = has ? PresetComboIndex(draft.Id) : 0; }
                finally { _suppressPresetEvent = false; }
            }

            if (_keyTestStatus != null && resetInputs)
            {
                _keyTestStatus.text = string.Empty;
                _keyTestStatus.color = DimColor;
            }

            if (_keyDot != null)
            {
                var keyed = has && (draft.HasKey || !string.IsNullOrEmpty(draft.ApiKey));
                _keyDot.color = keyed ? KeyOkColor : KeyMissingColor;
            }

            if (_apiKeyField != null)
            {
                var place = _apiKeyField.placeholder as Text;
                if (place != null)
                {
                    place.text = has && draft.HasKey
                        ? Strings.Get("model.api_key.placeholder_set")
                        : Strings.Get("model.api_key.placeholder");
                    place.color = PlaceholderColor;
                }
                if (resetInputs)
                {
                    _suppressFieldEvents = true;
                    try { _apiKeyField.text = has ? draft.ApiKey : string.Empty; }
                    finally { _suppressFieldEvents = false; }
                }
            }

            if (_baseUrlField != null)
            {
                if (resetInputs || !_baseUrlField.isFocused)
                {
                    _suppressFieldEvents = true;
                    try { _baseUrlField.text = has ? draft.BaseUrl : string.Empty; }
                    finally { _suppressFieldEvents = false; }
                }
            }

            if (_modelCount != null)
                _modelCount.text = has ? Strings.Get("model.count", draft.Models.Count) : string.Empty;

            if (_editorHint != null)
            {
                if (!has)
                {
                    _editorHint.text = Strings.Get("model.provider.missing");
                    _editorHint.color = HintWarnColor;
                }
                else if (draft.Models.Count == 0)
                {
                    _editorHint.text = Strings.Get("model.none_hint");
                    _editorHint.color = HintWarnColor;
                }
                else if (_dirty)
                {
                    _editorHint.text = Strings.Get("model.hint.save");
                    _editorHint.color = HintColor;
                }
                else
                {
                    _editorHint.text = Strings.Get("model.hint.select");
                    _editorHint.color = DimColor;
                }
            }
        }

        private static void SelectProvider(string id)
        {
            _selectedProvider = id;
            RebuildProviderList();
            RebuildModelList();
            RefreshEditor(resetInputs: true);
        }

        private static void OnAddProvider()
        {
            var id = (Trim(_addProviderField) ?? string.Empty).ToLowerInvariant();
            if (string.IsNullOrEmpty(id))
            {
                SetEditorHint(Strings.Get("model.provider.id_required"), true);
                return;
            }
            if (!IsValidProviderId(id))
            {
                SetEditorHint(Strings.Get("model.provider.id_invalid"), true);
                return;
            }
            foreach (var provider in _providers)
            {
                if (provider.Id != id) continue;
                SelectProvider(id);
                SetEditorHint(Strings.Get("model.provider.duplicate"), true);
                return;
            }

            var draft = new ProviderDraft
            {
                Id = id,
                Name = DisplayName(id),
                HasKey = false,
                BaseUrl = string.Empty,
            };
            _providers.Add(draft);
            _removed.Remove(id);
            _selectedProvider = id;
            _dirty = true;
            if (_addProviderField != null) _addProviderField.text = string.Empty;
            RebuildAll();
            SetEditorHint(Strings.Get("model.provider.added"), false);
        }

        private static void OnDeleteProvider()
        {
            var draft = SelectedDraft;
            if (draft == null) return;
            if (_providers.Count <= 1)
            {
                SetEditorHint(Strings.Get("model.provider.keep_one"), true);
                return;
            }

            _removed.Add(draft.Id);
            _providers.Remove(draft);
            if (_activeProvider == draft.Id)
            {
                _activeProvider = _providers[0].Id;
                _activeModel = _providers[0].Models.Count > 0 ? _providers[0].Models[0].Id : string.Empty;
            }
            _selectedProvider = _providers[0].Id;
            _dirty = true;
            RebuildAll();
            SetHint(Strings.Get("model.provider.deleted"), false);
        }

        private static void OnAddModel()
        {
            var draft = SelectedDraft;
            if (draft == null) return;

            var id = Trim(_addModelField);
            if (string.IsNullOrEmpty(id))
            {
                SetEditorHint(Strings.Get("model.id.required"), true);
                return;
            }
            foreach (var model in draft.Models)
            {
                if (model.Id != id) continue;
                SetEditorHint(Strings.Get("model.duplicate"), true);
                return;
            }

            draft.Models.Add(new ModelDraft { Id = id, Name = id });
            if (draft.Id == _activeProvider && string.IsNullOrEmpty(_activeModel))
                _activeModel = id;
            _dirty = true;
            if (_addModelField != null) _addModelField.text = string.Empty;
            RebuildModelList();
            RefreshEditor(resetInputs: false);
            SetEditorHint(Strings.Get("model.added"), false);
        }

        private static void RemoveModel(string providerId, string modelId)
        {
            ProviderDraft draft = null;
            foreach (var provider in _providers)
                if (provider.Id == providerId) draft = provider;
            if (draft == null) return;

            draft.Models.RemoveAll(model => model.Id == modelId);
            if (providerId == _activeProvider && modelId == _activeModel)
            {
                _activeModel = draft.Models.Count > 0 ? draft.Models[0].Id : string.Empty;
            }
            _dirty = true;
            RebuildModelList();
            RefreshEditor(resetInputs: false);
        }

        private static void SetActiveModel(string providerId, string modelId)
        {
            _activeProvider = providerId;
            _activeModel = modelId;
            foreach (var provider in _providers)
                provider.IsActive = provider.Id == providerId;
            _dirty = true;
            RebuildProviderList();
            RebuildModelList();
            RefreshEditor(resetInputs: false);
            SetHint(Strings.Get("model.active"), false);
        }

        private static void OnApiKeyChanged(string value)
        {
            if (_suppressFieldEvents) return;
            var draft = SelectedDraft;
            if (draft == null) return;
            draft.ApiKey = value ?? string.Empty;
            _dirty = true;
            if (_keyTestStatus != null)
            {
                _keyTestStatus.text = string.Empty;
                _keyTestStatus.color = DimColor;
            }
            if (_keyDot != null)
                _keyDot.color = draft.HasKey || !string.IsNullOrEmpty(draft.ApiKey)
                    ? KeyOkColor
                    : KeyMissingColor;
        }

        private static void OnBaseUrlChanged(string value)
        {
            if (_suppressFieldEvents) return;
            var draft = SelectedDraft;
            if (draft == null) return;
            draft.BaseUrl = value ?? string.Empty;
            _dirty = true;
            if (_keyTestStatus != null)
            {
                _keyTestStatus.text = string.Empty;
                _keyTestStatus.color = DimColor;
            }
        }

        private static void Save()
        {
            if (_client == null)
            {
                SetHint(Strings.Get("model.save.offline"), false);
                return;
            }
            if (_providers.Count == 0)
            {
                SetHint(Strings.Get("model.save.no_provider"), false);
                return;
            }

            foreach (var provider in _providers)
            {
                if (provider.Models.Count > 0) continue;
                _selectedProvider = provider.Id;
                SelectProvider(provider.Id);
                SetEditorHint(Strings.Get("model.save.provider_no_model", provider.Name), true);
                return;
            }
            foreach (var provider in _providers)
            {
                if (IsKnownProvider(provider.Id)) continue;
                if (!string.IsNullOrEmpty((provider.BaseUrl ?? string.Empty).Trim())) continue;
                _selectedProvider = provider.Id;
                SelectProvider(provider.Id);
                SetEditorHint(Strings.Get("model.save.provider_no_url", provider.Name), true);
                return;
            }

            if (string.IsNullOrEmpty(_activeProvider) || string.IsNullOrEmpty(_activeModel))
            {
                var first = _providers[0];
                _activeProvider = first.Id;
                _activeModel = first.Models.Count > 0 ? first.Models[0].Id : string.Empty;
            }

            var providerConfig = JsonValue.NewObject();
            foreach (var provider in _providers)
            {
                var entry = JsonValue.NewObject();
                var key = provider.ApiKey != null ? provider.ApiKey.Trim() : string.Empty;
                if (key.Length > 0) entry.Set("apiKey", key);
                entry.Set("baseUrl",
                    string.IsNullOrEmpty(provider.BaseUrl) ? JsonValue.Null : JsonValue.Of(provider.BaseUrl.Trim()));

                var models = JsonValue.NewArray();
                foreach (var model in provider.Models)
                {
                    var item = JsonValue.NewObject();
                    item.Set("id", model.Id);
                    item.Set("name", string.IsNullOrEmpty(model.Name) ? model.Id : model.Name);
                    models.Add(item);
                }
                entry.Set("models", models);
                providerConfig.Set(provider.Id, entry);
            }

            var remove = JsonValue.NewArray();
            foreach (var id in _removed) remove.Add(id);

            var envId = _client.SendConfigSet(
                null, null, null, null, null,
                providerConfig, remove, _activeProvider, _activeModel);

            if (string.IsNullOrEmpty(envId))
            {
                SetHint(Strings.Get("model.save.not_sent"), false);
                Plugin.Log.LogWarning("[模型页] 配置未发送（客户端未就绪）。");
                return;
            }

            foreach (var provider in _providers)
            {
                if (!string.IsNullOrEmpty(provider.ApiKey)) provider.HasKey = true;
                provider.ApiKey = string.Empty;
            }
            _suppressFieldEvents = true;
            try { if (_apiKeyField != null) _apiKeyField.text = string.Empty; }
            finally { _suppressFieldEvents = false; }
            _dirty = false;
            SetHint(Strings.Get("model.save.submitted"), true);
            Plugin.Log.LogInfo(
                $"[模型页] 已提交 {_providers.Count} 个供应商，当前 {_activeProvider}/{_activeModel}。");
        }

        private static void SeedDefaults()
        {
            if (_providers.Count > 0) return;
            var draft = new ProviderDraft
            {
                Id = DefaultProvider,
                Name = "DeepSeek",
                HasKey = false,
                BaseUrl = string.Empty,
            };
            _providers.Add(draft);
            _selectedProvider = DefaultProvider;
            _activeProvider = DefaultProvider;
            _activeModel = DefaultModel;
        }

        private static string DisplayName(string id)
        {
            switch ((id ?? string.Empty).ToLowerInvariant())
            {
                case "deepseek": return "DeepSeek";
                case "openai": return "OpenAI";
                case "anthropic": return "Anthropic";
                case "google": return "Google";
                case "openrouter": return "OpenRouter";
                case "xai": return "xAI";
                case "groq": return "Groq";
                case "mistral": return "Mistral";
                case "cerebras": return "Cerebras";
                case "moonshotai": return "Moonshot";
                case "minimax": return "MiniMax";
                case "zai": return "Z.ai";
                case "together": return "Together";
                case "fireworks": return "Fireworks";
                case "nvidia": return "NVIDIA";
                case "github-copilot": return "GitHub Copilot";
                default: return id;
            }
        }

        private static bool IsKnownProvider(string id)
        {
            switch ((id ?? string.Empty).ToLowerInvariant())
            {
                case "deepseek":
                case "openai":
                case "anthropic":
                case "google":
                case "google-vertex":
                case "amazon-bedrock":
                case "openrouter":
                case "xai":
                case "groq":
                case "mistral":
                case "cerebras":
                case "nvidia":
                case "together":
                case "fireworks":
                case "moonshotai":
                case "moonshotai-cn":
                case "minimax":
                case "minimax-cn":
                case "zai":
                case "zai-coding-cn":
                case "github-copilot":
                case "vercel-ai-gateway":
                case "openai-codex":
                case "azure-openai-responses":
                case "qwen":
                case "qwen-token-plan":
                case "huggingface":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsValidProviderId(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            foreach (var c in id)
            {
                var ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                         || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        private static string Trim(InputField field)
        {
            return field != null && field.text != null ? field.text.Trim() : null;
        }

        private static void SetHint(string text, bool ok)
        {
            if (_hint == null) return;
            _hint.text = text;
            _hint.color = ok ? HintOkColor : HintWarnColor;
        }

        private static void SetEditorHint(string text, bool warn)
        {
            if (_editorHint == null) return;
            _editorHint.text = text;
            _editorHint.color = warn ? HintWarnColor : HintColor;
        }
    }
}
