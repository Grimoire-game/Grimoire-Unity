using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace Grimoire.PluginV2.Editor
{
    internal sealed partial class GrimoireContentLibraryView
    {
        private event Action SceneBindingChoicesChanged;

        internal void ShowSceneBindingPicker(Rect anchor, GameObject target)
        {
            if (IsSceneTarget(target))
                UnityEditor.PopupWindow.Show(anchor, new SceneBindingPicker(this, target, anchor.width));
        }

        private sealed class SceneBindingPicker : PopupWindowContent
        {
            private readonly GrimoireContentLibraryView _library;
            private readonly GameObject _target;
            private readonly string _context;
            private readonly float _width;
            private readonly List<Item> _matches = new List<Item>();
            private ToolbarSearchField _search;
            private ListView _list;
            private Label _status;

            internal SceneBindingPicker(GrimoireContentLibraryView library, GameObject target, float width)
            {
                _library = library;
                _target = target;
                _context = GrimoireContentSync.CurrentContext();
                _width = Mathf.Clamp(width, 280f, 520f);
            }

            public override Vector2 GetWindowSize() => new Vector2(_width, 270f);

            public override void OnOpen()
            {
                var root = editorWindow.rootVisualElement;
                _search = new ToolbarSearchField { value = _target.name };
                _search.style.width = StyleKeyword.Auto;
                _search.style.marginTop = 4;
                _search.style.marginBottom = 4;
                root.Add(_search);
                _status = new Label();
                _status.style.whiteSpace = WhiteSpace.Normal;
                root.Add(_status);
                _list = new ListView(_matches, 38, MakeRow, BindRow) { selectionType = SelectionType.Single };
                _list.style.flexGrow = 1;
                _list.onItemsChosen += chosen => Choose(chosen.OfType<Item>().FirstOrDefault());
                root.Add(_list);
                _search.RegisterValueChangedCallback(_ =>
                {
                    _list.ClearSelection();
                    Refresh();
                    if (_matches.Count > 0) _list.ScrollToItem(0);
                });
                _search.RegisterCallback<KeyDownEvent>(evt =>
                {
                    if (_matches.Count == 0 || !_list.enabledSelf) return;
                    if (evt.keyCode == KeyCode.DownArrow)
                    {
                        _list.selectedIndex = 0;
                        _list.Focus();
                    }
                    else if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                        Choose(_matches[0]);
                    else return;
                    evt.StopPropagation();
                }, TrickleDown.TrickleDown);
                root.RegisterCallback<KeyDownEvent>(evt =>
                {
                    if (evt.keyCode == KeyCode.Escape) editorWindow.Close();
                }, TrickleDown.TrickleDown);
                _library.SceneBindingChoicesChanged += Refresh;
                GrimoireContentSync.Changed += Refresh;
                Selection.selectionChanged += CloseOnSelectionChange;
                Refresh();
                var input = _search.Q<TextField>();
                input.schedule.Execute(() => { input.Focus(); input.SelectAll(); });
            }

            public override void OnClose()
            {
                _library.SceneBindingChoicesChanged -= Refresh;
                GrimoireContentSync.Changed -= Refresh;
                Selection.selectionChanged -= CloseOnSelectionChange;
            }

            private void CloseOnSelectionChange()
            {
                if (_target == null || _target != Selection.activeGameObject) editorWindow.Close();
            }

            private VisualElement MakeRow()
            {
                var row = new VisualElement();
                row.style.paddingLeft = 7;
                row.style.justifyContent = Justify.Center;
                var title = new Label();
                title.style.unityFontStyleAndWeight = FontStyle.Bold;
                row.Add(title);
                row.Add(new Label());
                row.RegisterCallback<ClickEvent>(evt =>
                {
                    if (evt.button == 0) Choose(row.userData as Item);
                });
                return row;
            }

            private void BindRow(VisualElement row, int index)
            {
                var item = _matches[index];
                row.userData = item;
                var current = IsCurrentBinding(item);
                row.SetEnabled(!current && item.ObjectAsset);
                ((Label)row[0]).text = item.Name;
                ((Label)row[1]).text = current ? item.Key + "  ·  Current binding" : item.ObjectAsset ? item.Key : item.Key + "  ·  Import first";
                row.tooltip = item.Folder + " / " + item.Name + "\n" + item.Key;
            }

            private void Refresh()
            {
                if (_context != GrimoireContentSync.CurrentContext() || !IsSceneTarget(_target))
                {
                    editorWindow.Close();
                    return;
                }
                var query = _search.value.Trim();
                var selectedId = (_list.selectedItem as Item)?.Id;
                _matches.Clear();
                _matches.AddRange(_library._items.Where(item => item.Type == Kind.Object &&
                        (Contains(item.Name, query) || Contains(item.Key, query) || Contains(item.Folder, query)))
                    .OrderByDescending(item => string.Equals(item.Name, query, StringComparison.OrdinalIgnoreCase)));
                _list.RefreshItems();
                var index = _matches.FindIndex(item => item.Id == selectedId);
                if (index >= 0) _list.SetSelectionWithoutNotify(new[] { index });
                else _list.ClearSelection();

                _list.SetEnabled(_library.CanChangeSceneBinding);
                var status = _library._objectError;
                if (string.IsNullOrEmpty(status))
                {
                    if (!_library._items.Any(item => item.ObjectAsset) && !_library._objectsLoading) status = "Sync Grimoire objects to bind them here.";
                    else if (EditorApplication.isPlayingOrWillChangePlaymode) status = "Exit Play mode to bind an object.";
                    else if (!_library.CanChangeSceneBinding) status = "Waiting for the current sync to finish…";
                    else if (_library._objectsLoading) status = "Loading objects…";
                    else if (_matches.Count == 0) status = _library._objects.Count == 0 && !string.IsNullOrEmpty(_library._message)
                        ? _library._message : "No matching objects.";
                }
                _status.text = status;
                _status.style.display = string.IsNullOrEmpty(status) ? DisplayStyle.None : DisplayStyle.Flex;
            }

            private bool IsCurrentBinding(Item item) =>
                item.ObjectAsset && _target.GetComponent<GrimoireObjectLink>()?.ObjectAsset == item.ObjectAsset;

            private void Choose(Item item)
            {
                if (item == null || !_library._active || _target != Selection.activeGameObject ||
                    !IsSceneTarget(_target) || !item.ObjectAsset || !_library.CanChangeSceneBinding || _context != GrimoireContentSync.CurrentContext() ||
                    IsCurrentBinding(item))
                    return;
                editorWindow.Close();
                _library.ChangeSceneBinding(_target, item);
            }
        }
    }
}
