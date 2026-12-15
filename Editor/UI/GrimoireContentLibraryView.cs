using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Grimoire.PluginV2.Internal;
using Newtonsoft.Json.Linq;
using Revision = Grimoire.PluginV2.Editor.GrimoireSyncChanges.Revision;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;

namespace Grimoire.PluginV2.Editor
{
    /// <summary>
    /// A single, dockable browser for the selected game's objects, dialogs and
    /// variables. The same window is used as a constrained picker by inspectors.
    /// </summary>
    internal sealed partial class GrimoireContentLibraryView
    {
        private enum Kind { Object, Dialog, Variable, DialogVariable }

        private sealed class Item
        {
            public string Id;
            public string Name;
            public string Key;
            public string Folder;
            public string Status;
            public string Source;
            public string Summary;
            public Kind Type;
            public Revision Revision;
            public ObjectSummary Object;
            public GrimoireObjectAsset ObjectAsset;
            public DialogSummary Dialog;
            public VariableResource Variable;
            public GrimoireVariable CachedVariable;
            public GrimoireDialogAsset Asset;
            public GrimoireDialogVariable DialogVariable;
        }

        private const int ObjectPageSize = 50;
        private const int DialogPageSize = 50;
        private const int VariablePageSize = 200;
        private const int MaxPages = 200;
        private const string AllFolder = "All content";
        private const string StylePath = "Packages/com.grimoire.plugin/Editor/UI/GrimoireContentLibrary.uss";

        private readonly List<ObjectSummary> _objects = new List<ObjectSummary>();
        private readonly List<DialogSummary> _dialogs = new List<DialogSummary>();
        private readonly List<VariableResource> _variables = new List<VariableResource>();
        private readonly List<Item> _items = new List<Item>();
        private readonly List<Item> _visible = new List<Item>();
        private readonly List<string> _folders = new List<string>();
        private readonly Dictionary<string, string> _folderPaths =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, ObjectViewDocument> _objectDetails =
            new Dictionary<string, ObjectViewDocument>(StringComparer.Ordinal);
        private readonly Dictionary<string, ApiResult<GrimoireObjectSnapshot>> _dialogSources =
            new Dictionary<string, ApiResult<GrimoireObjectSnapshot>>(StringComparer.Ordinal);
        private readonly Dictionary<string, DialogResource> _dialogDetails =
            new Dictionary<string, DialogResource>(StringComparer.Ordinal);
        private Dictionary<string, GrimoireDialogAsset> _imported =
            new Dictionary<string, GrimoireDialogAsset>(StringComparer.Ordinal);

        private List<GrimoireObjectAsset> _objectAssets = new List<GrimoireObjectAsset>();
        private GrimoireVariableLibrary _cachedVariables;
        private bool _remoteVariablesLoaded;
        private bool _objectsLoading;
        private bool _dialogsLoading;
        private bool _variablesLoading;
        private bool _foldersLoading;
        private bool _detailLoading;
        private readonly List<GrimoireObjectLink> _sceneLinks = new List<GrimoireObjectLink>();
        private bool _updatesOnly;
        private bool _canPullItem;
        private bool _binding;
        private GameObject _bindTarget;
        private string _bindTitle;
        internal event Action<GameObject> SceneBindingChanged;
        internal event Action<GrimoireObjectLink> SceneObjectLinkChanged;
        private string _objectError;
        private string _dialogError;
        private string _variableError;
        private string _folderError;
        private string _detailError;
        private string _detailFailedId;
        private string _message;
        private string _bindMessage;
        private Label _bindStatus;
        private string _bindItemId;
        private string _search = "";
        private string _folder = AllFolder;
        private string _selectedId;
        private readonly HashSet<Kind> _typeFilters = new HashSet<Kind>();
        private Kind? _pickerKind;
        private Action<ObjectSummary> _onObjectPicked;
        private Action<GrimoireDialogAsset> _onDialogPicked;
        private Action<string> _onVariablePicked;
        private int _refreshGeneration;
        private int _detailGeneration;
        private bool _active;
        private bool _suppressSelection;
        private Action _closePicker;

        private VisualElement _root;
        private VisualElement _folderList;
        private VisualElement _detailContent;
        private Button _filterDropdown;
        private VisualElement _pickerBar;
        private Button _folderPopup;
        private Label _breadcrumb;
        private Label _title;
        private Label _subtitle;
        private Label _resultsHeading;
        private Label _footer;
        private Label _notice;
        private VisualElement _syncSection;
        private Button _syncButton;
        private Button _checkUpdates;
        private ProgressBar _syncProgress;
        private Label _syncMessage;
        private TextField _searchField;
        private ListView _resultList;

        private bool IsPicker => _pickerKind.HasValue;

        internal void ConfigureObjectPicker(Action<ObjectSummary> onPicked, Action close)
        {
            _pickerKind = Kind.Object;
            _onObjectPicked = onPicked;
            _closePicker = close;
        }

        internal void ConfigureDialogPicker(Action<GrimoireDialogAsset> onPicked, Action close)
        {
            _pickerKind = Kind.Dialog;
            _onDialogPicked = onPicked;
            _closePicker = close;
        }

        internal void ConfigureVariablePicker(Action<string> onPicked, Action close)
        {
            _pickerKind = Kind.Variable;
            _onVariablePicked = onPicked;
            _closePicker = close;
        }

        internal void SetClosePicker(Action close) => _closePicker = close;

        internal void SelectDialog(string dialogId)
        {
            _selectedId = "dialog:" + dialogId;
            _folder = AllFolder;
            RenderItems();
        }

        internal void Activate()
        {
            _active = true;
            GrimoireSettings.Changed += OnWorkspaceChanged;
            GrimoireSettings.LocaleChanged += OnLocaleChanged;
            GrimoireGameLanguagePreview.Changed += OnGameLanguageChanged;
            GrimoireAuthSession.Changed += OnWorkspaceChanged;
            GrimoireDialogImporter.Imported += OnDialogImported;
            GrimoireVariableSync.Synced += OnVariablesSynced;
            GrimoireContentSync.Changed += OnSyncChanged;
            GrimoireContentSync.Completed += OnSyncCompleted;
            EditorApplication.projectChanged += OnProjectChanged;
            EditorApplication.hierarchyChanged += QueueLocalRefresh;
            Undo.undoRedoPerformed += QueueLocalRefresh;
            GrimoireLinkedFieldStore.Changed += QueueLocalRefresh;
            _canPullItem = GrimoireContentSync.CanPull;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            Selection.selectionChanged += OnSceneSelectionChanged;
            _folder = EditorPrefs.GetString(PrefKey("Folder"), AllFolder);
            _selectedId = EditorPrefs.GetString(PrefKey("Selected"), "");
        }

        internal void Deactivate()
        {
            _active = false;
            _refreshGeneration++;
            _detailGeneration++;
            GrimoireSettings.Changed -= OnWorkspaceChanged;
            GrimoireSettings.LocaleChanged -= OnLocaleChanged;
            GrimoireGameLanguagePreview.Changed -= OnGameLanguageChanged;
            GrimoireAuthSession.Changed -= OnWorkspaceChanged;
            GrimoireDialogImporter.Imported -= OnDialogImported;
            GrimoireVariableSync.Synced -= OnVariablesSynced;
            GrimoireContentSync.Changed -= OnSyncChanged;
            GrimoireContentSync.Completed -= OnSyncCompleted;
            EditorApplication.projectChanged -= OnProjectChanged;
            EditorApplication.hierarchyChanged -= QueueLocalRefresh;
            Undo.undoRedoPerformed -= QueueLocalRefresh;
            GrimoireLinkedFieldStore.Changed -= QueueLocalRefresh;
            EditorApplication.delayCall -= OnProjectChanged;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            Selection.selectionChanged -= OnSceneSelectionChanged;
        }

        private static string PrefKey(string suffix) =>
            $"GrimoireContentLibrary_{PlayerSettings.productGUID}_{GrimoireSettings.GameId}_{suffix}";

        private void OnWorkspaceChanged()
        {
            _folder = AllFolder;
            _selectedId = null;
            RefreshAll();
        }

        private void OnLocaleChanged()
        {
            _objectDetails.Clear();
            _detailGeneration++;
            _detailFailedId = null;
            _detailError = null;
            _detailLoading = false;
            RenderDetail();
            LoadSelectedDetail();
        }

        private void OnGameLanguageChanged()
        {
            if (_active) RenderDetail();
        }

        private void OnDialogImported(GrimoireDialogAsset _)
        {
            if (_active && !GrimoireContentSync.IsRunning) RefreshAll();
        }
        private void OnVariablesSynced(GrimoireVariableLibrary _) => OnProjectChanged();

        private void OnProjectChanged()
        {
            if (!_active || GrimoireContentSync.IsRunning) return;
            ReadLocalAssets();
            BuildItems();
        }

        private void QueueLocalRefresh()
        {
            if (IsPicker || GrimoireContentSync.IsRunning) return;
            EditorApplication.delayCall -= OnProjectChanged;
            EditorApplication.delayCall += OnProjectChanged;
        }

        private void OnPlayModeChanged(PlayModeStateChange _) => RenderDetail();

        private void OnSceneSelectionChanged()
        {
            if (_active && !IsPicker) RenderDetail();
        }

        internal void Build(VisualElement host, bool embedded)
        {
            _root = host;
            _root.Clear();
            _root.AddToClassList("grimoire-library");
            _root.EnableInClassList("embedded", embedded);
            _root.EnableInClassList("light", !EditorGUIUtility.isProSkin);
            var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(StylePath);
            if (sheet == null)
            {
                var guids = AssetDatabase.FindAssets("GrimoireContentLibrary t:StyleSheet");
                if (guids.Length > 0)
                {
                    sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(AssetDatabase.GUIDToAssetPath(guids[0]));
                }
            }
            if (sheet != null)
            {
                _root.styleSheets.Add(sheet);
            }

            BuildChrome();
            _root.RegisterCallback<GeometryChangedEvent>(evt =>
            {
                var width = evt.newRect.width;
                _root.EnableInClassList("compact", width < 850f);
                _root.EnableInClassList("medium", width >= 850f && width < 1100f);
            });
            RefreshAll();
        }

        private void BuildChrome()
        {
            var top = Row("topbar");
            _breadcrumb = new Label { name = "breadcrumb" };
            _breadcrumb.AddToClassList("breadcrumb");
            top.Add(_breadcrumb);
            top.Add(new Button(RefreshAll) { text = "Refresh" });
            if (IsPicker)
                top.Add(new Button(GrimoireConnectWindow.Open) { text = "Connect" });
            _root.Add(top);

            _pickerBar = Row("pickerbar");
            _pickerBar.Add(new Label(IsPicker ? "Picking for " + PickerLabel() : ""));
            _root.Add(_pickerBar);
            _pickerBar.style.display = IsPicker ? DisplayStyle.Flex : DisplayStyle.None;

            var titlebar = Row("titlebar");
            var titleStack = Column("title-stack");
            _title = new Label();
            _title.AddToClassList("title");
            _subtitle = new Label();
            _subtitle.AddToClassList("subtitle");
            titleStack.Add(_title);
            titleStack.Add(_subtitle);
            titlebar.Add(titleStack);
            _root.Add(titlebar);

            if (!IsPicker)
            {
                _syncSection = Column("sync-section");
                var syncHeading = Row("sync-heading");
                var syncText = Column("sync-text");
                var heading = new Label("Pull from Grimoire");
                heading.AddToClassList("sync-title");
                syncText.Add(heading);
                var description = new Label("Check source revisions for dialogs, variables and objects linked in open scenes.");
                description.AddToClassList("muted");
                syncText.Add(description);
                syncHeading.Add(syncText);
                _checkUpdates = new Button(ToggleUpdates) { text = _updatesOnly ? "Show all content" : "Check for updates" };
                _checkUpdates.tooltip = "Show new, changed and unverified items. Translation and dependency changes require a pull.";
                syncHeading.Add(_checkUpdates);
                _syncButton = new Button(PullContent);
                _syncButton.AddToClassList("primary");
                syncHeading.Add(_syncButton);
                _syncSection.Add(syncHeading);
                _syncProgress = new ProgressBar();
                _syncProgress.AddToClassList("sync-progress");
                _syncSection.Add(_syncProgress);
                _syncMessage = new Label();
                _syncMessage.AddToClassList("muted");
                _syncSection.Add(_syncMessage);
                _root.Add(_syncSection);
                OnSyncChanged();
            }

            _notice = new Label();
            _notice.AddToClassList("error-box");
            _root.Add(_notice);

            var searchbar = Row("searchbar");
            _folderPopup = new Button(ShowFolderMenu);
            _folderPopup.AddToClassList("folder-popup");
            searchbar.Add(_folderPopup);
            _searchField = new TextField("Search") { value = _search };
            _searchField.AddToClassList("search-field");
            _searchField.RegisterValueChangedCallback(evt =>
            {
                _search = evt.newValue ?? "";
                RenderItems();
            });
            searchbar.Add(_searchField);
            if (!IsPicker)
            {
                _filterDropdown = new Button(ShowTypeFilterMenu) { text = "Filters ▾" };
                _filterDropdown.AddToClassList("filter-dropdown");
                searchbar.Add(_filterDropdown);
            }
            _root.Add(searchbar);

            var panes = Row("panes");
            var folders = Column("folder-pane");
            folders.Add(Heading("Folders"));
            var folderScroll = new ScrollView();
            folderScroll.style.flexGrow = 1f;
            _folderList = folderScroll;
            folders.Add(folderScroll);
            panes.Add(folders);

            var results = Column("result-pane");
            _resultsHeading = Heading("Content");
            results.Add(_resultsHeading);
            _resultList = new ListView(_visible, 56, MakeRow, BindRow)
            {
                selectionType = SelectionType.Single,
            };
            _resultList.AddToClassList("result-list");
            _resultList.onSelectionChange += OnSelectionChange;
            _resultList.onItemsChosen += OnItemsChosen;
            results.Add(_resultList);
            panes.Add(results);

            var details = Column("details-pane");
            details.Add(Heading("Details"));
            var detailScroll = new ScrollView();
            detailScroll.AddToClassList("detail-scroll");
            _detailContent = Column("detail-content");
            detailScroll.Add(_detailContent);
            details.Add(detailScroll);
            panes.Add(details);
            _root.Add(panes);

            _footer = new Label();
            _footer.AddToClassList("footer");
            _root.Add(_footer);
        }

        private void OnSyncChanged()
        {
            if (_canPullItem != GrimoireContentSync.CanPull)
            {
                _canPullItem = GrimoireContentSync.CanPull;
                RenderDetail();
            }
            if (_syncSection == null) return;
            _checkUpdates.SetEnabled(GrimoireSettings.IsConfigured);
            UpdateSyncButton();
            _syncProgress.style.display = GrimoireContentSync.IsRunning ? DisplayStyle.Flex : DisplayStyle.None;
            _syncProgress.value = GrimoireContentSync.Progress * 100f;
            _syncProgress.title = GrimoireContentSync.Message ?? "Syncing content";
            var status = GrimoireContentSync.Summary;
            if (!string.IsNullOrEmpty(GrimoireContentSync.Warning))
                status = string.IsNullOrEmpty(status) ? GrimoireContentSync.Warning :
                    status + "\n" + GrimoireContentSync.Warning;
            if (!string.IsNullOrEmpty(GrimoireContentSync.Error))
                status = string.IsNullOrEmpty(status) ? GrimoireContentSync.Error :
                    status + "\n" + GrimoireContentSync.Error;
            if (string.IsNullOrEmpty(status) && GrimoireContentSync.IsRunning)
                status = GrimoireContentSync.Message;
            _syncMessage.text = status ?? "";
            _syncMessage.style.display = string.IsNullOrEmpty(status) ? DisplayStyle.None : DisplayStyle.Flex;
        }

        private void OnSyncCompleted()
        {
            if (_active && _root != null) RefreshAll();
        }

        private bool CanSyncChanges => !_objectsLoading && !_dialogsLoading && !_variablesLoading &&
            !_foldersLoading && _visible.Count > 0;

        private void UpdateSyncButton()
        {
            if (_syncButton == null) return;
            _syncButton.text = GrimoireContentSync.IsRunning ? "Syncing…" :
                _updatesOnly ? "Sync changes" : "Sync everything";
            _syncButton.SetEnabled(GrimoireContentSync.CanPull && (!_updatesOnly || CanSyncChanges));
        }

        private void PullContent()
        {
            if (!_updatesOnly)
            {
                GrimoireContentSync.PullNow();
                return;
            }
            if (!CanSyncChanges) return;
            var changes = new GrimoireSyncChanges();
            foreach (var item in _visible)
            {
                if (item.Variable != null) changes.Variables.Add(item.Variable);
                else if (item.Dialog != null) changes.Dialogs.Add(item.Dialog);
                else if (item.Object != null) changes.Objects.Add(item.Object);
            }
            GrimoireContentSync.PullChanges(changes);
        }

        private void ToggleUpdates()
        {
            _updatesOnly = !_updatesOnly;
            _checkUpdates.text = _updatesOnly ? "Show all content" : "Check for updates";
            if (!_updatesOnly)
            {
                RenderItems();
                return;
            }
            _folder = AllFolder;
            _typeFilters.Clear();
            _search = "";
            _searchField.SetValueWithoutNotify("");
            _selectedId = null;
            if (_objectsLoading || _dialogsLoading || _variablesLoading) RenderItems();
            else RefreshAll();
        }

        private static VisualElement Row(string className)
        {
            var element = new VisualElement();
            element.AddToClassList(className);
            element.style.flexDirection = FlexDirection.Row;
            return element;
        }

        private static VisualElement Column(string className)
        {
            var element = new VisualElement();
            element.AddToClassList(className);
            element.style.flexDirection = FlexDirection.Column;
            return element;
        }

        private static Label Heading(string title)
        {
            var label = new Label(title);
            label.AddToClassList("pane-heading");
            return label;
        }

        private string PickerLabel()
        {
            switch (_pickerKind)
            {
                case Kind.Object: return "Grimoire Object Link";
                case Kind.Dialog: return "dialog asset";
                default: return "variable reference";
            }
        }

        private void RefreshAll()
        {
            if (_root == null)
            {
                return;
            }

            var generation = ++_refreshGeneration;
            ++_detailGeneration;
            _detailLoading = false;
            _objects.Clear();
            _dialogs.Clear();
            _variables.Clear();
            _folderPaths.Clear();
            _objectDetails.Clear();
            _dialogDetails.Clear();
            _dialogSources.Clear();
            _remoteVariablesLoaded = false;
            _objectError = null;
            _dialogError = null;
            _variableError = null;
            _folderError = null;
            _detailError = null;
            _detailFailedId = null;
            ClearFinishedBinding();
            _message = null;
            _objectsLoading = false;
            _dialogsLoading = false;
            _variablesLoading = false;
            _foldersLoading = false;
            ReadLocalAssets();
            BuildItems();

            if (!GrimoireSettings.IsConfigured)
            {
                _message = "Sign in and choose a game to sync content from Grimoire.";
                RenderItems();
                return;
            }

            _objectsLoading = true;
            _dialogsLoading = true;
            _variablesLoading = true;
            _foldersLoading = true;
            RenderItems();
            BeginRemoteLoad(generation, GrimoireSettings.GameId);
        }

        internal void Refresh() => RefreshAll();

        private async void BeginRemoteLoad(int generation, string gameId)
        {
            try
            {
                if (!await GrimoireAuthSession.EnsureFreshTokenAsync())
                {
                    if (IsCurrent(generation, gameId))
                    {
                        _objectsLoading = _dialogsLoading = _variablesLoading = _foldersLoading = false;
                        _message = "Your Grimoire session has expired. Sign in again from Grimoire.";
                        RenderItems();
                    }
                    return;
                }

                if (!IsCurrent(generation, gameId))
                {
                    return;
                }

                await Task.WhenAll(
                    LoadFolderNames(generation, gameId),
                    LoadObjects(generation, gameId),
                    LoadDialogs(generation, gameId),
                    LoadVariables(generation, gameId));
            }
            catch (Exception ex)
            {
                if (IsCurrent(generation, gameId))
                {
                    _objectsLoading = _dialogsLoading = _variablesLoading = _foldersLoading = false;
                    _message = "Could not refresh the Content Library: " + ex.Message;
                    RenderItems();
                }
            }
        }

        private bool IsCurrent(int generation, string gameId) =>
            _active && generation == _refreshGeneration &&
            string.Equals(gameId, GrimoireSettings.GameId, StringComparison.Ordinal);

        private async Task LoadFolderNames(int generation, string gameId)
        {
            try
            {
                var result = await GrimoireApiClient.GetGameFoldersAsync(gameId);
                if (!IsCurrent(generation, gameId)) return;
                if (result.Success)
                {
                    foreach (var pair in CreateFolderPathMap(result.Data))
                        _folderPaths[pair.Key] = pair.Value;
                }
                else
                {
                    _folderError = "Folder names could not be loaded. Items with folder IDs are under Other folders.";
                }
                BuildItems();
            }
            catch (Exception)
            {
                if (IsCurrent(generation, gameId))
                    _folderError = "Folder names could not be loaded. Items with folder IDs are under Other folders.";
            }
            finally
            {
                if (IsCurrent(generation, gameId))
                {
                    _foldersLoading = false;
                    RenderItems();
                }
            }
        }

        internal static Dictionary<string, string> CreateFolderPathMap(GameFolderSection[] sections)
        {
            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var section in sections ?? Array.Empty<GameFolderSection>())
            {
                if (section == null) continue;
                var root = section.type == "library" ? "Objects"
                    : section.type == "dialogs" ? "Dialogs"
                    : section.type == "variables" ? "Variables" : null;
                if (root == null) continue;
                AddFolderPaths(paths, root, "", section.folders);
            }
            return paths;
        }

        private static void AddFolderPaths(Dictionary<string, string> paths, string root,
            string parentPath, GameFolderNode[] nodes)
        {
            foreach (var node in nodes ?? Array.Empty<GameFolderNode>())
            {
                if (node == null || string.IsNullOrWhiteSpace(node.id)) continue;
                var name = string.IsNullOrWhiteSpace(node.name) ? "Unnamed folder" : node.name.Trim();
                var path = string.IsNullOrEmpty(parentPath) ? name : parentPath + "/" + name;
                paths[root + ":" + node.id] = path;
                AddFolderPaths(paths, root, path, node.subfolder);
            }
        }

        private async Task LoadObjects(int generation, string gameId)
        {
            try
            {
                for (var page = 0; page < MaxPages; page++)
                {
                    var result = await GrimoireApiClient.ListObjectsAsync(
                        gameId, null, ObjectPageSize, page * ObjectPageSize);
                    if (!IsCurrent(generation, gameId)) return;
                    if (!result.Success)
                    {
                        _objectError = DescribeError("Objects", result.Error, result.HttpStatus);
                        break;
                    }

                    _objects.AddRange((result.Data ?? Array.Empty<ObjectSummary>())
                        .Where(item => item != null && !string.IsNullOrEmpty(item.id)));
                    BuildItems();
                    if (result.Data == null || result.Data.Length < ObjectPageSize) break;
                    if (page == MaxPages - 1) _objectError = "Objects: stopped after the maximum number of pages. Refresh to try again.";
                }
            }
            catch (Exception ex)
            {
                if (IsCurrent(generation, gameId)) _objectError = "Objects: " + ex.Message;
            }
            finally
            {
                if (IsCurrent(generation, gameId))
                {
                    _objectsLoading = false;
                    RenderItems();
                }
            }
        }

        private async Task LoadDialogSources(int generation, string gameId)
        {
            var objects = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var asset in _imported.Values.Where(asset => asset.GameId == gameId))
            foreach (var node in asset.Nodes)
            {
                var subject = node?.CollectionSubject;
                if (!string.IsNullOrEmpty(subject?.objectId) && !objects.ContainsKey(subject.objectId))
                    objects.Add(subject.objectId, false);
                if (node?.type == GrimoireDialogNodeType.FunctionCall && !string.IsNullOrEmpty(node.functionCall?.objectId))
                    objects[node.functionCall.objectId] = true;
            }

            // Template edits can change a resolved body even if both listed timestamps match.
            // Fetch each receiver once per refresh. Field-only branches need the ordinary Object View.
            const int batchSize = 3;
            var requests = objects.ToList();
            for (var i = 0; i < requests.Count; i += batchSize)
            {
                if (!IsCurrent(generation, gameId)) return;
                await Task.WhenAll(requests.Skip(i).Take(batchSize).Select(ReadSource));
            }
            if (IsCurrent(generation, gameId)) BuildItems();

            async Task ReadSource(KeyValuePair<string, bool> entry)
            {
                var result = await GrimoireApiClient.GetObjectViewAsync(gameId, entry.Key, includeLogic: entry.Value);
                if (!IsCurrent(generation, gameId)) return;
                if (result.Success && result.Data?.@object?.id == entry.Key)
                {
                    var snapshot = GrimoireObjectSnapshotMapper.FromDocument(result.Data);
                    snapshot.SyncedSourceRevision = result.Data.@object.updated_at;
                    _dialogSources[entry.Key] = ApiResult<GrimoireObjectSnapshot>.Ok(snapshot);
                }
                else
                {
                    _dialogSources[entry.Key] = ApiResult<GrimoireObjectSnapshot>.Fail(result.Error, result.Code, result.HttpStatus);
                    if (result.HttpStatus != 404 && string.IsNullOrEmpty(_dialogError))
                        _dialogError = $"Could not check the dialog dependency '{entry.Key}': {result.Error}";
                }
            }
        }

        private async Task LoadDialogs(int generation, string gameId)
        {
            try
            {
                for (var page = 0; page < MaxPages; page++)
                {
                    var result = await GrimoireApiClient.ListDialogsAsync(
                        gameId, null, DialogPageSize, page * DialogPageSize);
                    if (!IsCurrent(generation, gameId)) return;
                    if (!result.Success)
                    {
                        _dialogError = DescribeError("Dialogs", result.Error, result.HttpStatus);
                        break;
                    }

                    _dialogs.AddRange((result.Data ?? Array.Empty<DialogSummary>())
                        .Where(item => item != null && !string.IsNullOrEmpty(item.id)));
                    BuildItems();
                    if (result.Data == null || result.Data.Length < DialogPageSize) break;
                    if (page == MaxPages - 1) _dialogError = "Dialogs: stopped after the maximum number of pages. Refresh to try again.";
                }
                await LoadDialogSources(generation, gameId);
            }
            catch (Exception ex)
            {
                if (IsCurrent(generation, gameId)) _dialogError = "Dialogs: " + ex.Message;
            }
            finally
            {
                if (IsCurrent(generation, gameId))
                {
                    _dialogsLoading = false;
                    RenderItems();
                }
            }
        }

        private async Task LoadVariables(int generation, string gameId)
        {
            try
            {
                for (var page = 0; page < MaxPages; page++)
                {
                    var result = await GrimoireApiClient.ListVariablesAsync(
                        gameId, VariablePageSize, page * VariablePageSize);
                    if (!IsCurrent(generation, gameId)) return;
                    if (!result.Success)
                    {
                        _variableError = DescribeError("Variables", result.Error, result.HttpStatus);
                        break;
                    }

                    _remoteVariablesLoaded = true;
                    _variables.AddRange((result.Data ?? Array.Empty<VariableResource>())
                        .Where(item => item != null && !string.IsNullOrEmpty(item.id)));
                    BuildItems();
                    if (result.Data == null || result.Data.Length < VariablePageSize) break;
                    if (page == MaxPages - 1) _variableError = "Variables: stopped after the maximum number of pages. Refresh to try again.";
                }
            }
            catch (Exception ex)
            {
                if (IsCurrent(generation, gameId)) _variableError = "Variables: " + ex.Message;
            }
            finally
            {
                if (IsCurrent(generation, gameId))
                {
                    _variablesLoading = false;
                    RenderItems();
                }
            }
        }

        private static string DescribeError(string source, string error, long status) =>
            source + ": " + (string.IsNullOrEmpty(error) ? "Request failed" : error) +
            (status > 0 ? $" (HTTP {status})" : "");

        private void ReadLocalAssets()
        {
            if (!IsPicker) GrimoireGameEngineDirtyTracker.CollectSceneLinks(_sceneLinks);
            _imported = GrimoireDialogImporter.FindAllImported();
            _objectAssets = GrimoireObjectImporter.FindAll(GrimoireSettings.GameId).ToList();
            _cachedVariables = GrimoireVariableSync.FindLibrary();
            if (_cachedVariables != null &&
                !string.Equals(_cachedVariables.GameId, GrimoireSettings.GameId, StringComparison.Ordinal))
            {
                _cachedVariables = null;
            }
        }

        private void BuildItems()
        {
            _items.Clear();
            var gameId = GrimoireSettings.GameId;
            var dialogIds = new HashSet<string>(StringComparer.Ordinal);
            var linksByTarget = _sceneLinks.Where(link => link != null && (!link.ObjectAsset || link.ObjectAsset.GameId == gameId)).ToLookup(link =>
                !string.IsNullOrEmpty(link.CachedObjectId) ? "id:" + link.CachedObjectId : "key:" + link.ObjectKey,
                StringComparer.OrdinalIgnoreCase);

            var localObjects = _objectAssets.ToLookup(asset => asset.ObjectId, StringComparer.OrdinalIgnoreCase);
            var listedObjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var summary in _objects.GroupBy(item => item.id).Select(group => group.Last()))
            {
                var links = linksByTarget["id:" + summary.id].AsEnumerable();
                if (!string.IsNullOrEmpty(summary.code_id)) links = links.Concat(linksByTarget["key:" + summary.code_id]);
                listedObjects.Add(summary.id);
                var objectAsset = localObjects[summary.id].FirstOrDefault(asset => asset.GameId == gameId);
                var revision = GrimoireSyncChanges.CompareRevision(objectAsset, objectAsset?.UpdatedAt, summary.updated_at);
                if (revision == Revision.Current)
                {
                    var linkRevision = GrimoireSyncChanges.ObjectRevision(summary, links);
                    if (linkRevision != Revision.Untracked) revision = linkRevision;
                }
                _items.Add(new Item
                {
                    Id = "object:" + summary.id,
                    Name = Display(summary.name, summary.code_id, summary.id),
                    Key = Display(summary.code_id, summary.id),
                    Folder = ResolveFolder("Objects", summary.folder),
                    Revision = revision,
                    Status = RevisionLabel(revision, Display(summary.status, "Grimoire")),
                    Source = objectAsset ? "Grimoire + local asset" : "Grimoire API",
                    ObjectAsset = objectAsset,
                    Summary = Display(summary.template?.name, summary.type, "Object"),
                    Type = Kind.Object,
                    Object = summary,
                });
            }

            foreach (var asset in _objectAssets.Where(a => !listedObjects.Contains(a.ObjectId)))
            {
                _items.Add(new Item
                {
                    Id = string.IsNullOrEmpty(gameId) ? $"object:{asset.GameId}:{asset.ObjectId}" : "object:" + asset.ObjectId,
                    Name = Display(asset.DisplayName, asset.ObjectKey, asset.ObjectId),
                    Key = Display(asset.ObjectKey, asset.ObjectId),
                    Folder = Folder("Objects", "Imported assets"),
                    Status = "Local asset",
                    Source = "Imported object asset",
                    Type = Kind.Object,
                    ObjectAsset = asset,
                    Object = new ObjectSummary { id = asset.ObjectId, game_id = asset.GameId, code_id = asset.ObjectKey,
                        name = asset.DisplayName, updated_at = asset.UpdatedAt },
                });
            }

            foreach (var summary in _dialogs.GroupBy(item => item.id).Select(group => group.Last()))
            {
                dialogIds.Add(summary.id);
                _imported.TryGetValue(summary.id, out var asset);
                if (asset != null && asset.GameId != gameId) asset = null;
                var revision = GrimoireSyncChanges.DialogRevision(asset, summary.updated_at, _dialogSources);
                _items.Add(new Item
                {
                    Id = "dialog:" + summary.id,
                    Name = Display(summary.name, summary.dialog_key, summary.id),
                    Key = Display(summary.dialog_key, summary.id),
                    Folder = ResolveFolder("Dialogs", summary.folder),
                    Revision = revision,
                    Status = RevisionLabel(revision, "Imported"),
                    Source = asset != null ? "Grimoire + local asset" : "Grimoire API",
                    Summary = asset != null ? $"{asset.Nodes.Count} nodes" : "Dialog",
                    Type = Kind.Dialog,
                    Dialog = summary,
                    Asset = asset,
                });
            }

            foreach (var pair in _imported)
            {
                var asset = pair.Value;
                if (asset == null || asset.GameId != gameId) continue;
                if (!dialogIds.Contains(pair.Key))
                {
                    _items.Add(new Item
                    {
                        Id = "dialog:" + pair.Key,
                        Name = asset.DisplayName,
                        Key = Display(asset.DialogKey, asset.DialogId),
                        Folder = Folder("Dialogs", "Imported assets"),
                        Status = "Local asset",
                        Source = "Imported dialog asset",
                        Summary = $"{asset.Nodes.Count} nodes",
                        Type = Kind.Dialog,
                        Asset = asset,
                    });
                }

                foreach (var variable in asset.Variables)
                {
                    if (variable == null || string.IsNullOrWhiteSpace(variable.name)) continue;
                    _items.Add(new Item
                    {
                        Id = "dialog-variable:" + pair.Key + ":" + variable.name,
                        Name = variable.name,
                        Key = Display(asset.DialogKey, asset.DialogId) + "/" + variable.name,
                        Folder = Folder("Variables", "Dialog/" + asset.DisplayName),
                        Status = "Imported",
                        Source = "Dialog asset: " + asset.DisplayName,
                        Summary = variable.type,
                        Type = Kind.DialogVariable,
                        Asset = asset,
                        DialogVariable = variable,
                    });
                }
            }

            if (_remoteVariablesLoaded)
            {
                foreach (var variable in _variables.GroupBy(item => item.id).Select(group => group.Last()))
                {
                    var cached = _cachedVariables?.FindVariable(variable.id);
                    var revision = GrimoireSyncChanges.CompareRevision(cached != null, cached?.UpdatedAt, variable.updated_at);
                    _items.Add(new Item
                    {
                        Id = "variable:" + variable.id,
                        Name = Display(variable.name, variable.id),
                        Key = Display(variable.name, variable.id),
                        Folder = ResolveFolder("Variables", !string.IsNullOrWhiteSpace(variable.folder)
                            ? variable.folder : variable.group),
                        Revision = revision,
                        Status = RevisionLabel(revision, "Synced"),
                        Source = "Grimoire API",
                        Summary = $"{variable.elements?.Length ?? 0} elements · {variable.element_type}",
                        Type = Kind.Variable,
                        Variable = variable,
                        CachedVariable = cached,
                    });
                }
            }
            else if (_cachedVariables != null)
            {
                foreach (var variable in _cachedVariables.Variables)
                {
                    if (variable == null) continue;
                    _items.Add(new Item
                    {
                        Id = "variable:" + variable.Id,
                        Name = Display(variable.Name, variable.Id),
                        Key = Display(variable.Name, variable.Id),
                        Folder = Folder("Variables", variable.Group),
                        Status = "Synced copy",
                        Source = "Local GrimoireVariables asset",
                        Summary = $"{variable.Elements.Count} elements · {variable.ElementType}",
                        Type = Kind.Variable,
                        CachedVariable = variable,
                    });
                }
            }

            _items.Sort((a, b) =>
            {
                var byKind = CategoryOrder(a.Type).CompareTo(CategoryOrder(b.Type));
                return byKind != 0 ? byKind : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            BuildFolders();
            RenderItems();
        }

        private static int CategoryOrder(Kind kind) =>
            kind == Kind.Object ? 0 : kind == Kind.Dialog ? 1 : 2;

        private static string RevisionLabel(Revision revision, string fallback)
        {
            switch (revision)
            {
                case Revision.Missing: return "Needs first sync";
                case Revision.Unknown: return "Revision unknown";
                case Revision.Changed: return "Update available";
                case Revision.Current: return "Source revision matches";
                default: return fallback;
            }
        }

        private static string Display(params string[] values) =>
            values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "(unnamed)";

        internal static string Folder(string root, string path)
        {
            var clean = (path ?? "").Replace('\\', '/').Split('/')
                .Select(part => part.Trim())
                .Where(part => part.Length > 0 && part != "." && part != "..")
                .ToList();
            if (clean.Count > 0 && string.Equals(clean[0], root, StringComparison.OrdinalIgnoreCase))
            {
                clean.RemoveAt(0);
            }
            if (clean.Count == 0) clean.Add("Unfiled");
            return root + "/" + string.Join("/", clean);
        }

        private string ResolveFolder(string root, string path)
        {
            if (IsOpaqueFolderId(path))
                return _folderPaths.TryGetValue(root + ":" + path, out var namedPath)
                    ? Folder(root, namedPath) : root + "/Other folders";
            return Folder(root, path);
        }

        internal static bool IsOpaqueFolderId(string value) =>
            !string.IsNullOrWhiteSpace(value) &&
            (value.Length >= 8 && value.All(char.IsDigit) || Guid.TryParse(value, out _));

        private void BuildFolders()
        {
            _folders.Clear();
            _folders.Add(AllFolder);
            _folders.Add("Objects");
            _folders.Add("Dialogs");
            _folders.Add("Variables");
            foreach (var item in _items)
            {
                var parts = item.Folder.Split('/');
                for (var count = 2; count <= parts.Length; count++)
                {
                    var path = string.Join("/", parts.Take(count));
                    if (!_folders.Contains(path)) _folders.Add(path);
                }
            }
            _folders.Sort((a, b) =>
            {
                if (a == AllFolder) return -1;
                if (b == AllFolder) return 1;
                var aOrder = a.StartsWith("Objects", StringComparison.Ordinal) ? 0
                    : a.StartsWith("Dialogs", StringComparison.Ordinal) ? 1 : 2;
                var bOrder = b.StartsWith("Objects", StringComparison.Ordinal) ? 0
                    : b.StartsWith("Dialogs", StringComparison.Ordinal) ? 1 : 2;
                return aOrder != bOrder ? aOrder.CompareTo(bOrder)
                    : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            });
        }

        private void ShowTypeFilterMenu()
        {
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("All types"), _typeFilters.Count == 0, () =>
            {
                _typeFilters.Clear();
                RenderItems();
            });
            AddTypeFilter(menu, "Objects", Kind.Object);
            AddTypeFilter(menu, "Dialogs", Kind.Dialog);
            AddTypeFilter(menu, "Variables", Kind.Variable);
            menu.ShowAsContext();
        }

        private void AddTypeFilter(GenericMenu menu, string label, Kind kind)
        {
            menu.AddItem(new GUIContent(label), _typeFilters.Contains(kind), () =>
            {
                if (!_typeFilters.Add(kind)) _typeFilters.Remove(kind);
                RenderItems();
            });
        }

        private void SetFolder(string path)
        {
            _folder = path;
            if (!IsPicker) EditorPrefs.SetString(PrefKey("Folder"), path);
            RenderItems();
        }

        private void ShowFolderMenu()
        {
            var menu = new GenericMenu();
            foreach (var path in _folders)
            {
                var selected = path;
                menu.AddItem(new GUIContent(path), path == _folder, () => SetFolder(selected));
            }
            menu.ShowAsContext();
        }

        private static bool NeedsSync(Item item) =>
            item.Revision != Revision.Untracked && item.Revision != Revision.Current;

        private bool Allowed(Item item)
        {
            if (_updatesOnly && !NeedsSync(item)) return false;
            if (_pickerKind == Kind.Object && item.Type != Kind.Object) return false;
            if (_pickerKind == Kind.Dialog && item.Type != Kind.Dialog) return false;
            if (_pickerKind == Kind.Variable && item.Type != Kind.Variable && item.Type != Kind.DialogVariable) return false;
            if (!IsPicker && _typeFilters.Count > 0 && !_typeFilters.Contains(item.Type) &&
                !(item.Type == Kind.DialogVariable && _typeFilters.Contains(Kind.Variable))) return false;
            if (_folder != AllFolder && item.Folder != _folder &&
                !item.Folder.StartsWith(_folder + "/", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrWhiteSpace(_search)) return true;
            var query = _search.Trim();
            return Contains(item.Name, query) || Contains(item.Key, query) ||
                Contains(item.Folder, query) || Contains(item.Status, query) ||
                Contains(item.Summary, query) || Contains(item.Id, query) ||
                Contains(ValueText(item.DialogVariable?.initialValue?.ToObject()), query) ||
                item.Variable?.elements?.Any(element => element != null &&
                    (Contains(element.name, query) || Contains(ValueText(element.value), query))) == true ||
                item.CachedVariable?.Elements.Any(element => element != null &&
                    (Contains(element.Name, query) || Contains(ValueText(element.AuthoredValue), query))) == true;
        }

        private static bool Contains(string source, string query) =>
            !string.IsNullOrEmpty(source) && source.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

        private void RenderItems()
        {
            SceneBindingChoicesChanged?.Invoke();
            if (_root == null || _resultList == null) return;
            if (!_folders.Contains(_folder)) _folder = AllFolder;
            _visible.Clear();
            _visible.AddRange(_items.Where(Allowed));
            UpdateSyncButton();
            _suppressSelection = true;
            _resultList.Rebuild();
            var selectedIndex = _visible.FindIndex(item => item.Id == _selectedId);
            if (_updatesOnly && selectedIndex < 0) _selectedId = null;
            if (selectedIndex >= 0) _resultList.SetSelectionWithoutNotify(new[] { selectedIndex });
            else _resultList.ClearSelection();
            _suppressSelection = false;

            _breadcrumb.text = "Grimoire  /  " + (IsPicker ? PickerLabel() : "Content Library");
            _title.text = IsPicker ? "Pick " + PickerLabel() : "Content Library";
            _subtitle.text = "Objects, dialogs and variables for " +
                (string.IsNullOrEmpty(GrimoireSettings.GameId) ? "your selected game" : GrimoireSettings.GameId);
            _folderPopup.text = _folder + " ▾";
            _resultsHeading.text = (_updatesOnly ? "Items to sync" : _folder) + "  ·  " + _visible.Count;
            _footer.text = $"{_items.Count} items · {_objects.Count} objects · {_dialogs.Count} dialogs · " +
                $"{(_remoteVariablesLoaded ? _variables.Count : _cachedVariables?.Variables.Count ?? 0)} game variables" +
                (_objectsLoading || _dialogsLoading || _variablesLoading || _foldersLoading ? " · Loading…" : "");
            if (!IsPicker && _filterDropdown != null)
            {
                _filterDropdown.text = _typeFilters.Count == 0 ? "Filters ▾" : $"Filters ({_typeFilters.Count}) ▾";
                _filterDropdown.EnableInClassList("selected", _typeFilters.Count > 0);
            }
            var errors = new[] { _message, _objectError, _dialogError, _variableError, _folderError }
                .Where(value => !string.IsNullOrEmpty(value)).ToArray();
            _notice.text = string.Join("\n", errors);
            _notice.style.display = errors.Length == 0 ? DisplayStyle.None : DisplayStyle.Flex;
            RenderFolders();
            RenderDetail();
            if (selectedIndex >= 0) LoadSelectedDetail();
        }

        private void RenderFolders()
        {
            _folderList.Clear();
            foreach (var path in _folders)
            {
                if (_pickerKind == Kind.Object && path != AllFolder && !path.StartsWith("Objects", StringComparison.Ordinal)) continue;
                if (_pickerKind == Kind.Dialog && path != AllFolder && !path.StartsWith("Dialogs", StringComparison.Ordinal)) continue;
                if (_pickerKind == Kind.Variable && path != AllFolder && !path.StartsWith("Variables", StringComparison.Ordinal)) continue;
                var current = path;
                var count = _items.Count(item => (!_updatesOnly || NeedsSync(item)) &&
                    (path == AllFolder || item.Folder == path ||
                    item.Folder.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)) &&
                    (!_pickerKind.HasValue || _pickerKind == Kind.Object && item.Type == Kind.Object ||
                     _pickerKind == Kind.Dialog && item.Type == Kind.Dialog ||
                     _pickerKind == Kind.Variable && (item.Type == Kind.Variable || item.Type == Kind.DialogVariable)));
                var row = Row("folder-row");
                if (path == _folder) row.AddToClassList("selected");
                var indent = Math.Max(0, path.Count(character => character == '/')) * 11;
                row.style.paddingLeft = 10 + indent;
                var name = new Label(path == AllFolder ? path : path.Split('/').Last());
                name.AddToClassList("folder-name");
                row.Add(name);
                var number = new Label(count.ToString(CultureInfo.InvariantCulture));
                number.AddToClassList("folder-count");
                row.Add(number);
                row.RegisterCallback<MouseUpEvent>(_ => SetFolder(current));
                _folderList.Add(row);
            }
        }

        private static VisualElement MakeRow()
        {
            var row = Row("result-row");
            var main = Column("result-main");
            main.Add(new Label { name = "name" });
            main.Add(new Label { name = "meta" });
            row.Add(main);
            var side = Column("result-side");
            side.Add(new Label { name = "summary" });
            side.Add(new Label { name = "status" });
            row.Add(side);
            return row;
        }

        private void BindRow(VisualElement row, int index)
        {
            if (index < 0 || index >= _visible.Count) return;
            var item = _visible[index];
            var name = row.Q<Label>("name");
            name.text = item.Name;
            name.AddToClassList("result-name");
            var meta = row.Q<Label>("meta");
            meta.text = item.Key + "  ·  " + item.Folder;
            meta.AddToClassList("result-meta");
            var summary = row.Q<Label>("summary");
            summary.text = item.Summary;
            summary.AddToClassList("result-summary");
            var status = row.Q<Label>("status");
            status.text = item.Status;
            status.AddToClassList("result-status");
        }

        private void OnSelectionChange(IEnumerable<object> selection)
        {
            if (_suppressSelection) return;
            var item = selection.OfType<Item>().FirstOrDefault();
            _selectedId = item?.Id;
            if (!IsPicker) EditorPrefs.SetString(PrefKey("Selected"), _selectedId ?? "");
            ++_detailGeneration;
            _detailError = null;
            _detailFailedId = null;
            _detailLoading = false;
            ClearFinishedBinding();
            RenderDetail();
            LoadSelectedDetail();
        }

        private void OnItemsChosen(IEnumerable<object> selection)
        {
            var item = selection.OfType<Item>().FirstOrDefault();
            if (item != null && IsPicker && (item.Type != Kind.Object || item.ObjectAsset)) Pick(item);
        }

        private Item SelectedItem() => _items.FirstOrDefault(item => item.Id == _selectedId);

        private void RenderDetail()
        {
            if (_detailContent == null) return;
            _bindStatus = null;
            _detailContent.Clear();
            var item = SelectedItem();
            if (item == null)
            {
                var loading = _objectsLoading || _dialogsLoading || _variablesLoading;
                Info(_updatesOnly && _visible.Count == 0
                    ? loading ? "Checking source revisions…" : "No items match this update view."
                    : _items.Count == 0 && loading ? "Loading content…" : "Select an item to inspect its values and copy its key.");
                return;
            }

            GrimoireGameLanguagePreview.EnsureLoaded();
            var kind = item.Type == Kind.DialogVariable ? "DIALOG VARIABLE" : item.Type.ToString().ToUpperInvariant();
            DetailLabel(kind, "detail-kind");
            DetailLabel(item.Type == Kind.Object && item.Object != null &&
                _objectDetails.TryGetValue(item.Object.id, out var namedDocument) &&
                !string.IsNullOrEmpty(namedDocument?.@object?.name)
                    ? namedDocument.@object.name : item.Name, "detail-name");
            DetailLabel(item.Key, "detail-key");
            var actions = Row("actions");
            if (IsPicker)
            {
                var canPick = item.Type == Kind.Object ? item.ObjectAsset != null : item.Type != Kind.Dialog || item.Asset != null;
                var pick = new Button(() => Pick(item)) { text = canPick ? "Use selection" : "Import to use" };
                pick.AddToClassList("primary");
                pick.SetEnabled(canPick);
                actions.Add(pick);
            }
            if (item.Asset != null)
            {
                actions.Add(new Button(() => EditorGUIUtility.PingObject(item.Asset)) { text = "Ping asset" });
            }
            if (item.ObjectAsset)
                actions.Add(new Button(() => EditorGUIUtility.PingObject(item.ObjectAsset)) { text = "Ping asset" });
            if (item.Object != null && item.Revision != Revision.Untracked)
            {
                var sync = new Button(() => SyncItem(item)) { text = item.ObjectAsset ? "Update imported object" : "Import object into project" };
                sync.SetEnabled(GrimoireContentSync.CanPull);
                actions.Add(sync);
            }
            if (actions.childCount > 0) _detailContent.Add(actions);
            if (item.Type == Kind.Object && !IsPicker) RenderSceneBinding(item);
            Section("Overview");
            ValueRow("Folder", item.Folder);
            var folderId = item.Type == Kind.Object ? item.Object?.folder
                : item.Type == Kind.Dialog ? item.Dialog?.folder
                : item.Type == Kind.Variable ? item.Variable?.folder : null;
            if (IsOpaqueFolderId(folderId) && item.Folder.EndsWith("/Other folders", StringComparison.Ordinal))
                ValueRow("Folder ID", folderId);
            ValueRow("Source", item.Source);
            ValueRow("Status", item.Status);
            var workflowStatus = item.Object?.status ?? item.Variable?.status;
            if (!string.IsNullOrEmpty(workflowStatus) && workflowStatus != item.Status)
                ValueRow("Grimoire status", workflowStatus);

            if (_detailLoading) Info("Loading values…");
            if (!string.IsNullOrEmpty(_detailError)) Info(_detailError);
            switch (item.Type)
            {
                case Kind.Object: RenderObject(item); break;
                case Kind.Dialog: RenderDialog(item); break;
                case Kind.Variable: RenderVariable(item); break;
                case Kind.DialogVariable: RenderDialogVariable(item); break;
            }
        }

        private void RenderObject(Item item)
        {
            if (item.Object == null) return;
            _objectDetails.TryGetValue(item.Object.id, out var document);
            var snapshot = document != null ? GrimoireObjectSnapshotMapper.FromDocument(document) : item.ObjectAsset?.Snapshot;
            if (snapshot == null) return;
            RenderObjectFunctions(snapshot.Logic);
            string section = null;
            foreach (var field in snapshot.Fields)
            {
                if (field == null) continue;
                if (field.SectionTitle != section)
                {
                    section = field.SectionTitle;
                    Section(string.IsNullOrEmpty(section) ? "Fields" : section);
                }
                var values = field.IsReference
                    ? field.References.Where(reference => reference != null).Select(reference => reference.DisplayName).ToArray()
                    : field.Multiple ? field.GetDisplayValues(GrimoireSettings.Locale).ToArray()
                    : new[] { field.GetDisplayValue(GrimoireSettings.Locale) };
                ValueRow(field.DisplayLabel, string.Join(", ", values), field.FieldType);
            }
            if (snapshot.Fields.Count == 0) Info("This object has no fields.");
        }

        private void RenderObjectFunctions(GrimoireObjectLogic logic)
        {
            Section("Functions");
            if (logic == null || logic.version == 0)
            {
                Info("Function data is unavailable from the connected API.");
                return;
            }
            if (!logic.IsSupported)
            {
                Info($"Update the plugin to read logic version {logic.version}.");
                return;
            }
            if (logic.functions == null || logic.functions.Length == 0)
            {
                Info("No public functions defined.");
                return;
            }

            foreach (var fn in logic.functions)
            {
                if (string.IsNullOrEmpty(fn?.name)) continue;
                var row = Row("value-header");
                var name = new Label(fn.name) { enableRichText = false, tooltip = fn.name };
                name.AddToClassList("value-label");
                row.Add(name);
                var call = GrimoireObjectLinkEditor.FunctionCallCode(fn.name);
                row.Add(new Button(() => EditorGUIUtility.systemCopyBuffer = call) { text = "Copy call", tooltip = call });
                _detailContent.Add(row);
                if (!string.IsNullOrEmpty(fn.error)) Info(fn.error);
            }
        }

        private void RenderSceneBinding(Item item)
        {
            Section("Scene binding");
            var target = Selection.activeGameObject;
            if (!IsSceneTarget(target))
            {
                Info("Select a GameObject in the scene to bind this Grimoire object.");
                return;
            }

            var link = target.GetComponent<GrimoireObjectLink>();
            var current = link != null && link.HasKey ? link.ObjectKey : link?.CachedObjectId;
            if (link != null)
                Info(link.IsLinked ? $"'{target.name}' is linked to {current}."
                    : $"'{target.name}' is unlinked. Binding will use its existing Object Link component.");

            var actions = Row("actions");
            var boundToSelection = link != null && link.ObjectAsset == item.ObjectAsset && link.CachedObjectId == item.Object.id &&
                link.ApiSnapshot?.ObjectId == item.Object.id && link.ObjectKey == (item.Object.code_id ?? "");
            if (!boundToSelection)
            {
                var bind = new Button(() => ChangeSceneBinding(target, item))
                {
                    text = link == null ? $"Bind to selected: {target.name}" :
                        link.IsLinked ? $"Relink to {item.Name}" : $"Link to {item.Name}",
                    tooltip = $"Use '{item.Name}' for the Object Link on '{target.name}'.",
                };
                bind.AddToClassList("primary");
                bind.AddToClassList("bind-button");
                bind.SetEnabled(CanChangeSceneBinding && item.ObjectAsset != null);
                actions.Add(bind);
            }
            if (link != null)
            {
                var remove = CreateUnlinkButton(link, item.Id);
                remove.AddToClassList("bind-button");
                actions.Add(remove);
            }
            _detailContent.Add(actions);
            if (_bindTarget == target && _bindItemId == item.Id && !string.IsNullOrEmpty(_bindMessage))
                _bindStatus = DetailLabel(_bindMessage, "info-box");
        }

        internal Button CreateUnlinkButton(GrimoireObjectLink link, string libraryItemId = null)
        {
            var target = link.gameObject;
            var dependency = ComponentRequiringLink(link);
            var button = new Button(() =>
            {
                if (link != null) ChangeSceneBinding(target, null, libraryItemId);
            })
            {
                text = libraryItemId != null && dependency == null ? "Remove Object Link" : "Unlink",
                tooltip = dependency == null ? $"Remove the Grimoire Object Link from '{target.name}'."
                    : $"Clear the binding and keep the Object Link required by {dependency.GetType().Name}.",
            };
            void UpdateAvailability() => button.SetEnabled(CanChangeSceneBinding && link != null &&
                IsSceneTarget(target) && (dependency == null || link.IsLinked || link.HasSnapshot));
            button.RegisterCallback<AttachToPanelEvent>(_ =>
            {
                GrimoireContentSync.Changed += UpdateAvailability;
                UpdateAvailability();
            });
            button.RegisterCallback<DetachFromPanelEvent>(_ => GrimoireContentSync.Changed -= UpdateAvailability);
            UpdateAvailability();
            return button;
        }

        private bool CanChangeSceneBinding => !_binding && !GrimoireGameEngineSync.IsPlayModeBlocked &&
            !GrimoireContentSync.IsRunning && !GrimoireContentSync.IsSyncingItem;

        private static bool IsSceneTarget(GameObject target) => target != null && target.scene.IsValid() &&
            target.scene.isLoaded && !EditorUtility.IsPersistent(target) &&
            StageUtility.GetStageHandle(target) == StageUtility.GetMainStageHandle();

        private static Component ComponentRequiringLink(GrimoireObjectLink link)
        {
            var components = link.GetComponents<Component>();
            bool NeedsLink(Type type) => type != null && type.IsInstanceOfType(link) &&
                !components.Any(other => other != null && other != link && type.IsInstanceOfType(other));
            foreach (var component in components)
            {
                if (component == null || component == link) continue;
                foreach (RequireComponent requirement in component.GetType().GetCustomAttributes(typeof(RequireComponent), true))
                    if (NeedsLink(requirement.m_Type0) || NeedsLink(requirement.m_Type1) || NeedsLink(requirement.m_Type2))
                        return component;
            }
            return null;
        }

        internal string SceneBindingMessageFor(GameObject target) => _bindTarget == target ? _bindMessage : null;

        internal string ActiveSceneBindingFor(GameObject target) => _binding && _bindTarget == target ? _bindTitle : null;

        internal void ClearFinishedBinding()
        {
            if (_binding) return;
            _bindMessage = null;
            _bindItemId = null;
        }

        private void ReportBindingProgress(string message)
        {
            _bindMessage = message;
            if (_bindStatus != null) _bindStatus.text = message;
            SceneBindingChanged?.Invoke(_bindTarget);
        }

        private async void ChangeSceneBinding(GameObject target, Item item, string libraryItemId = null)
        {
            if (!CanChangeSceneBinding || !IsSceneTarget(target) || target != Selection.activeGameObject) return;
            var remove = item == null;
            var link = target.GetComponent<GrimoireObjectLink>();
            if (remove && link == null) return;
            var previous = GrimoireGameEngineSync.CaptureIdentity(link);
            var originalKey = link != null ? link.ObjectKey : null;
            if (link != null && link.IsLinked && string.IsNullOrEmpty(previous.ObjectId))
            {
                previous.ObjectId = link.ApiSnapshot?.ObjectId;
                if (string.IsNullOrEmpty(previous.ObjectId) && link.HasKey)
                    previous.ObjectId = _objects.FirstOrDefault(obj =>
                        string.Equals(obj.code_id, originalKey, StringComparison.OrdinalIgnoreCase))?.id;
            }

            var context = GrimoireContentSync.CurrentContext();
            var gameId = GrimoireSettings.GameId;
            if (!remove && (!item.ObjectAsset || (!string.IsNullOrEmpty(gameId) && item.ObjectAsset.GameId != gameId))) return;
            var syncStarted = GrimoireContentSync.BeginItemSync();
            _binding = true;
            _bindTarget = target;
            _bindItemId = item?.Id ?? libraryItemId;
            _bindTitle = remove ? $"Unlinking {target.name}…" : $"Linking to {item.Name}…";
            string localResult = null;
            try
            {
                _bindMessage = remove ? $"Removing the link from '{target.name}'…" : $"Linking '{target.name}' to '{item.Name}'…";
                SceneBindingChanged?.Invoke(target);
                RenderDetail();
                if (remove)
                {
                    var kept = RemoveSceneLink(link);
                    _bindMessage = kept ? $"Unlinked '{target.name}'." : $"Removed the Object Link from '{target.name}'.";
                }
                else
                {
                    link = ApplySceneBinding(target, item.ObjectAsset);
                    GrimoireObjectKeyResolver.RememberSummary(item.ObjectAsset.GameId, item.Object);
                    _bindMessage = $"Linked '{target.name}' to '{item.Name}'.";
                }

                localResult = _bindMessage;
                SceneObjectLinkChanged?.Invoke(link);
                if (!GrimoireContentSync.CanApply(context))
                {
                    _bindMessage = localResult + " Scene registration requires a connection to Grimoire.";
                    return;
                }
                ReportBindingProgress(localResult + " Syncing scene binding with Grimoire…");
                if (_active) RenderDetail();
                if (previous.GameId == gameId && !string.IsNullOrEmpty(previous.ObjectId) &&
                    (remove || !string.Equals(previous.ObjectId, item.Object.id, StringComparison.OrdinalIgnoreCase)))
                {
                    var removed = await GrimoireGameEngineSync.RemoveAsync(null, previous);
                    if (!removed.Success) localResult += $" Previous scene binding cleanup failed: {removed.Error}";
                }
                if (!remove && link != null && link.CachedObjectId == item.Object.id && GrimoireContentSync.CanApply(context))
                {
                    var upsert = await GrimoireGameEngineSync.UpsertAsync(link);
                    if (upsert.Success && link != null && link.CachedObjectId == item.Object.id)
                        GrimoireGameEngineSyncHooks.Remember(link);
                    if (!upsert.Success) localResult += $" Scene sync failed: {upsert.Error}";
                }
                _bindMessage = localResult;
            }
            catch (Exception ex)
            {
                _bindMessage = localResult == null ? $"Could not change the scene link: {ex.Message}" :
                    $"{localResult} Scene sync failed: {ex.Message}";
            }
            finally
            {
                _binding = false;
                if (syncStarted) GrimoireContentSync.EndItemSync();
                if (_active) RenderDetail();
                SceneBindingChanged?.Invoke(target);
            }
        }

        internal static GrimoireObjectLink ApplySceneBinding(GameObject target, GrimoireObjectAsset asset)
        {
            var link = target.GetComponent<GrimoireObjectLink>();
            if (link == null) link = Undo.AddComponent<GrimoireObjectLink>(target);
            var sameObject = link.ObjectAsset ? link.ObjectAsset == asset :
                !string.IsNullOrEmpty(link.CachedObjectId) ? link.CachedObjectId == asset.ObjectId :
                link.HasKey && string.Equals(link.ObjectKey, asset.ObjectKey, StringComparison.OrdinalIgnoreCase);
            Undo.RecordObject(link, "Bind Grimoire object");
            if (!sameObject) ClearSceneBinding(link);
            link.BindAsset(asset, sameObject);
            EditorUtility.SetDirty(link);
            GrimoireLinkedFieldStore.NotifyExternalChange();
            PrefabUtility.RecordPrefabInstancePropertyModifications(link);
            GrimoireDialogObjectResolver.InvalidateSceneScan();
            GrimoireObjectCache.NotifyUpdated();
            return link;
        }

        internal static bool RemoveSceneLink(GrimoireObjectLink link)
        {
            bool keep = ComponentRequiringLink(link) != null;
            if (keep)
            {
                Undo.RecordObject(link, "Unlink Grimoire object");
                ClearSceneBinding(link);
                PrefabUtility.RecordPrefabInstancePropertyModifications(link);
                EditorUtility.SetDirty(link);
            }
            else
            {
                // The caller queues remote cleanup using the identity captured before destruction.
                GrimoireGameEngineSyncHooks.Forget(link);
                Undo.DestroyObjectImmediate(link);
            }
            GrimoireDialogObjectResolver.InvalidateSceneScan();
            GrimoireLinkedFieldStore.NotifyExternalChange();
            GrimoireObjectCache.NotifyUpdated();
            return keep;
        }

        private static void ClearSceneBinding(GrimoireObjectLink link)
        {
            GrimoireGameEngineSyncHooks.Forget(link);
            link.ObjectKey = "";
            link.CachedObjectId = "";
            link.VersionKey = "";
            link.VersionFieldAliases.Clear();
            link.ClearLinkedFields();
            GrimoireGameEngineDirtyTracker.Forget(link);
        }

        private void RenderDialog(Item item)
        {
            if (item.Dialog != null && GrimoireSettings.IsConfigured)
            {
                var import = new Button(() => SyncItem(item))
                {
                    text = item.Asset == null ? "Import dialog into project" : "Update imported dialog"
                };
                import.AddToClassList("primary");
                import.SetEnabled(GrimoireContentSync.CanPull);
                _detailContent.Add(import);
            }
            var asset = item.Asset;
            if (asset != null)
            {
                if (!string.IsNullOrEmpty(asset.Description)) Info(asset.Description);
                Section("Imported nodes · " + asset.Nodes.Count);
                Info("Copy a node's start call and assign this imported asset to a GrimoireDialogAsset field named dialogAsset in your script.");
                foreach (var node in asset.Nodes.Where(node => node != null))
                {
                    var identifier = string.IsNullOrEmpty(node.identifier) ? node.id : node.identifier;
                    RenderDialogNode(Display(node.name, node.identifier, node.id),
                        identifier, node.type.ToString(),
                        GrimoireGameLanguagePreview.DisplayText(node.stringId, node.text),
                        identifier == asset.StartingNode);
                    foreach (var option in node.options?.Where(option => option != null) ??
                             Enumerable.Empty<GrimoireDialogOption>())
                        ValueRow("↳ Choice", GrimoireGameLanguagePreview.DisplayText(option.stringId, option.text));
                }
                Section("Dialog variables · " + asset.Variables.Count);
                foreach (var variable in asset.Variables.Where(variable => variable != null))
                {
                    ValueRow(variable.name, ValueText(variable.initialValue?.ToObject()), variable.type);
                }
            }
            else if (item.Dialog != null) Info("Import this dialog to use it in a Unity component.");

            if (item.Dialog == null || !_dialogDetails.TryGetValue(item.Dialog.id, out var resource)) return;
            if (asset == null)
            {
                if (!string.IsNullOrEmpty(resource.description)) Info(resource.description);
                var nodes = GrimoireDialogImporter.NormalizeNodes(resource.data, out var startingNode);
                Section("Nodes · " + nodes.Count);
                Info("Import this dialog before using its start calls in a build. Assign the imported asset to a GrimoireDialogAsset field named dialogAsset.");
                foreach (var node in nodes)
                {
                    var identifier = string.IsNullOrEmpty(node.node_identifier) ? node.id : node.node_identifier;
                    RenderDialogNode(Display(node.name, node.node_identifier, node.id),
                        identifier, node.type,
                        GrimoireGameLanguagePreview.DisplayText(node.string_id, node.text),
                        identifier == startingNode);
                    foreach (var option in (node.options ?? Array.Empty<DialogOptionDto>()).Where(option => option != null))
                        ValueRow("↳ Choice", GrimoireGameLanguagePreview.DisplayText(option.string_id, option.option_text));
                }
                Section("Dialog variables · " + (resource.data?.variables?.Length ?? 0));
                foreach (var variable in (resource.data?.variables ?? Array.Empty<DialogVariableDto>()).Where(variable => variable != null))
                {
                    ValueRow(variable.name, ValueText(variable.initialValue), variable.type);
                }
            }
        }

        private void RenderDialogNode(string title, string identifier, string type, string preview, bool isStart)
        {
            var card = Column("value-card");
            var header = Row("value-header");
            var label = new Label(title);
            label.AddToClassList("value-label");
            header.Add(label);
            var kind = new Label(isStart ? type + " · START" : type);
            kind.AddToClassList("value-type");
            header.Add(kind);
            card.Add(header);
            var key = new Label(string.IsNullOrEmpty(identifier) ? "No node identifier" : identifier);
            key.AddToClassList("dialog-node-key");
            card.Add(key);
            if (!string.IsNullOrEmpty(preview))
            {
                var text = new Label(preview);
                text.AddToClassList("value-text");
                card.Add(text);
            }
            if (!string.IsNullOrEmpty(identifier))
            {
                var snippet = GrimoireDialogStartCode.ForNode(identifier);
                var code = new Label(snippet);
                code.AddToClassList("dialog-node-code");
                card.Add(code);
                card.Add(new Button(() => EditorGUIUtility.systemCopyBuffer = snippet)
                    { text = "Copy start code" });
            }
            _detailContent.Add(card);
        }

        private void RenderVariable(Item item)
        {
            var resource = item.Variable;
            if (resource != null)
            {
                if (!string.IsNullOrEmpty(resource.description)) Info(resource.description);
                Section("Elements · " + (resource.elements?.Length ?? 0));
                foreach (var element in (resource.elements ?? Array.Empty<VariableElementDto>()).Where(element => element != null))
                {
                    var authored = element.value ?? (object)element.name;
                    ValueRow(Display(GrimoireGameLanguagePreview.DisplayText(element.string_id, element.name), element.id),
                        ValueText(authored), resource.element_type);
                    if (EditorApplication.isPlaying && _cachedVariables != null &&
                        _cachedVariables.TryGetElement(element.id, out _))
                        ValueRow("Play mode value", ValueText(GrimoireVariables.GetValue(element.id)));
                    if (element.range_min.HasValue && element.range_max.HasValue)
                        ValueRow("Allowed range", $"{element.range_min} – {element.range_max}");
                }
            }
            else if (item.CachedVariable != null)
            {
                var variable = item.CachedVariable;
                if (!string.IsNullOrEmpty(variable.Description)) Info(variable.Description);
                Section("Elements · " + variable.Elements.Count);
                foreach (var element in variable.Elements.Where(element => element != null))
                {
                    var value = EditorApplication.isPlaying ? GrimoireVariables.GetValue(element.Id)
                        : element.AuthoredValue ?? (object)element.DisplayName;
                    var displayName = element.GetDisplayName(GrimoireSettings.Locale);
                    ValueRow(displayName, ValueText(value), variable.ElementType);
                }
            }
            if (resource != null && GrimoireSettings.IsConfigured && !IsPicker)
            {
                var sync = new Button(() => SyncItem(item)) { text = "Sync this variable" };
                sync.SetEnabled(GrimoireContentSync.CanPull);
                _detailContent.Add(sync);
                _detailContent.Add(new Button(GrimoireConnectWindow.OpenVariables) { text = "Variable sync options" });
            }
        }

        private void RenderDialogVariable(Item item)
        {
            var variable = item.DialogVariable;
            if (variable == null) return;
            if (!string.IsNullOrEmpty(variable.description)) Info(variable.description);
            ValueRow("Type", variable.type);
            ValueRow("Authored value", ValueText(variable.initialValue?.ToObject()));
            if (variable.hasRange) ValueRow("Allowed range", $"{variable.rangeMin} – {variable.rangeMax}");
            if (EditorApplication.isPlaying && item.Asset != null)
            {
                var player = UnityEngine.Object.FindObjectOfType<GrimoireDialogPlayer>();
                if (player != null) ValueRow("Play mode value", ValueText(player.GetVariable<object>(item.Asset, variable.name)));
            }
        }

        private Label DetailLabel(string value, string className)
        {
            var label = new Label(value ?? "");
            label.AddToClassList(className);
            _detailContent.Add(label);
            return label;
        }

        private void Section(string title)
        {
            DetailLabel(title, "detail-section");
        }

        private void Info(string message)
        {
            DetailLabel(message, "info-box");
        }

        private void ValueRow(string label, string value, string hint = null)
        {
            var card = Column("value-card");
            var header = Row("value-header");
            var caption = new Label(label);
            caption.AddToClassList("value-label");
            header.Add(caption);
            if (!string.IsNullOrEmpty(hint))
            {
                var type = new Label(hint);
                type.AddToClassList("value-type");
                header.Add(type);
            }
            card.Add(header);
            var text = new Label(string.IsNullOrEmpty(value) ? "Not set" : value);
            text.AddToClassList("value-text");
            card.Add(text);
            _detailContent.Add(card);
        }

        private static string ValueText(object value)
        {
            if (value == null) return "";
            if (value is JValue json) value = json.Value;
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        }

        private async void LoadSelectedDetail()
        {
            var item = SelectedItem();
            if (item == null || !GrimoireSettings.IsConfigured || _detailLoading ||
                item.Id == _detailFailedId) return;
            var isObject = item.Type == Kind.Object && item.Object != null && !item.ObjectAsset &&
                !_objectDetails.ContainsKey(item.Object.id);
            var isDialog = item.Type == Kind.Dialog && item.Dialog != null &&
                !_dialogDetails.ContainsKey(item.Dialog.id);
            if (!isObject && !isDialog) return;

            var generation = ++_detailGeneration;
            var gameId = GrimoireSettings.GameId;
            _detailLoading = true;
            _detailError = null;
            RenderDetail();
            try
            {
                if (!await GrimoireAuthSession.EnsureFreshTokenAsync())
                {
                    if (IsCurrentDetail(generation, gameId))
                    {
                        _detailError = "Sign in again to load values.";
                        _detailFailedId = item.Id;
                    }
                    return;
                }
                if (isObject)
                {
                    var result = await GrimoireApiClient.GetObjectViewAsync(
                        gameId, item.Object.id, GrimoireSettings.Locale, includeLogic: true);
                    if (!IsCurrentDetail(generation, gameId)) return;
                    if (result.Success && result.Data != null) _objectDetails[item.Object.id] = result.Data;
                    else
                    {
                        _detailError = DescribeError("Object values", result.Error, result.HttpStatus);
                        _detailFailedId = item.Id;
                    }
                }
                else
                {
                    var result = await GrimoireApiClient.GetDialogAsync(gameId, item.Dialog.id);
                    if (!IsCurrentDetail(generation, gameId)) return;
                    if (result.Success && result.Data != null) _dialogDetails[item.Dialog.id] = result.Data;
                    else
                    {
                        _detailError = DescribeError("Dialog values", result.Error, result.HttpStatus);
                        _detailFailedId = item.Id;
                    }
                }
            }
            catch (Exception ex)
            {
                if (IsCurrentDetail(generation, gameId))
                {
                    _detailError = ex.Message;
                    _detailFailedId = item.Id;
                }
            }
            finally
            {
                if (IsCurrentDetail(generation, gameId))
                {
                    _detailLoading = false;
                    RenderDetail();
                }
            }
        }

        private bool IsCurrentDetail(int generation, string gameId) =>
            _active && generation == _detailGeneration &&
            string.Equals(gameId, GrimoireSettings.GameId, StringComparison.Ordinal);

        private void Pick(Item item)
        {
            if (item.Type == Kind.Object && item.Object != null) _onObjectPicked?.Invoke(item.Object);
            else if (item.Type == Kind.Dialog && item.Asset != null) _onDialogPicked?.Invoke(item.Asset);
            else if (item.Type == Kind.Variable || item.Type == Kind.DialogVariable)
                _onVariablePicked?.Invoke(item.Type == Kind.Variable
                    ? item.Variable?.id ?? item.CachedVariable?.Id : item.Key);
            else return;
            _closePicker?.Invoke();
        }

        private async void SyncItem(Item item)
        {
            if (!GrimoireContentSync.BeginItemSync()) return;
            var gameId = GrimoireSettings.GameId;
            var context = GrimoireContentSync.CurrentContext();
            try
            {
                _message = "Syncing " + item.Name + "…";
                RenderItems();
                string notes = null;
                switch (item.Type)
                {
                    case Kind.Dialog:
                        var dialog = await GrimoireDialogImporter.ImportAsync(gameId, item.Dialog.id,
                            syncVariables: IsPicker);
                        if (!dialog.Success) throw new InvalidOperationException(DescribeError("Dialog", dialog.Error, dialog.HttpStatus));
                        item.Dialog.updated_at = dialog.Data.UpdatedAt;
                        notes = string.Join("\n", GrimoireDialogImporter.LastImportNotes);
                        break;
                    case Kind.Variable:
                        var variable = await GrimoireVariableSync.SyncOneAsync(gameId, item.Variable.id);
                        if (!variable.Success) throw new InvalidOperationException(DescribeError("Variable", variable.Error, variable.HttpStatus));
                        var index = _variables.IndexOf(item.Variable);
                        if (index >= 0) _variables[index] = variable.Data;
                        break;
                    case Kind.Object:
                        var obj = await GrimoireSyncEverything.SyncObjectAsync(gameId, item.Object);
                        if (!obj.Success) throw new InvalidOperationException(DescribeError("Object", obj.Error, obj.HttpStatus));
                        item.Object.updated_at = obj.Data.@object.updated_at;
                        if (context == GrimoireContentSync.CurrentContext())
                        {
                            if (_selectedId == item.Id)
                            {
                                _detailGeneration++;
                                _detailLoading = false;
                                _detailError = _detailFailedId = null;
                            }
                            if (string.IsNullOrEmpty(GrimoireSettings.Locale)) _objectDetails[item.Object.id] = obj.Data;
                            else _objectDetails.Remove(item.Object.id);
                        }
                        break;
                }
                if (_active && context == GrimoireContentSync.CurrentContext())
                    _message = "Synced " + item.Name + "." + (string.IsNullOrEmpty(notes) ? "" : "\n" + notes);
            }
            catch (Exception ex)
            {
                if (_active && context == GrimoireContentSync.CurrentContext()) _message = ex.Message;
            }
            finally
            {
                GrimoireContentSync.EndItemSync();
                if (_active) OnProjectChanged();
            }
        }
    }
}
