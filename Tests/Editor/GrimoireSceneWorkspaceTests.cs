using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;

namespace Grimoire.PluginV2.Editor.Tests
{
    public sealed class GrimoireSceneWorkspaceTests
    {
        [Test]
        public void PendingTransformKeepsSceneControlsStableBetweenChanges()
        {
            var target = new GameObject("Pending scene object");
            var link = target.AddComponent<GrimoireObjectLink>();
            link.ObjectKey = "house/player";
            GrimoireGameEngineDirtyTracker.MarkClean(link);
            var notifications = 0;
            void OnChanged() => notifications++;
            GrimoireGameEngineDirtyTracker.Changed += OnChanged;
            try
            {
                target.transform.position = Vector3.right;
                Assert.IsTrue(GrimoireGameEngineDirtyTracker.FindPending(link).PositionDirty);
                Assert.AreEqual(1, notifications);
                GrimoireGameEngineDirtyTracker.GetPendingChanges();
                Assert.AreEqual(1, notifications, "An unchanged pending edit must not rebuild the Scene controls.");

                target.transform.position = 2f * Vector3.right;
                Assert.AreEqual(target.transform.position, GrimoireGameEngineDirtyTracker.FindPending(link).Position);
                Assert.AreEqual(2, notifications);
                target.transform.position = Vector3.zero;
                Assert.IsFalse(GrimoireGameEngineDirtyTracker.IsGameEngineDirty(link));
                Assert.AreEqual(3, notifications);
            }
            finally
            {
                GrimoireGameEngineDirtyTracker.Changed -= OnChanged;
                Object.DestroyImmediate(target);
            }
        }

        [Test]
        public void UnlinkedChildAppearsAndSelectionStaysInSyncWithHierarchy()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var root = new GameObject("Grimoire Scene Test Root");
            var child = new GameObject("Unlinked Child");
            child.transform.SetParent(root.transform);
            var placeholder = child.AddComponent<GrimoireObjectLink>();
            var view = new GrimoireSceneWorkspaceView(_ => null, _ => null, _ => { });
            try
            {
                var host = new VisualElement();
                view.Build(host, new GrimoireContentLibraryView());
                view.Activate();
                var list = host.Q<ListView>();

                Selection.activeGameObject = child;
                view.RefreshSelection();
                var childIndex = list.selectedIndex;
                Assert.That(childIndex, Is.GreaterThanOrEqualTo(0),
                    "The unlinked child should be in the Scene list.");
                Assert.That(host.Q<Label>(className: "scene-link-name").text, Is.EqualTo("Ready to bind"));
                Assert.That(host.Query<Button>().ToList().Exists(button => button.text == "Bind Grimoire object ▾"), Is.True);
                Assert.That(host.Query<Button>().ToList().Exists(button => button.text == "Unlink"), Is.False);
                Assert.IsTrue(host.Query<Label>().ToList().Exists(label => label.text.EndsWith("2 unlinked")));

                placeholder.CachedObjectId = "assigned-uuid";
                view.Refresh();
                Assert.That(host.Q<Label>(className: "scene-linked-badge").text, Is.EqualTo("Linked"));
                Assert.That(host.Query<Button>().ToList().Exists(button => button.text == "Change binding ▾"), Is.True);
                Assert.That(host.Query<Button>().ToList().Exists(button => button.text == "Unlink" && button.enabledSelf), Is.True);
                Assert.IsTrue(host.Query<Label>().ToList().Exists(label => label.text.EndsWith("1 unlinked")));

                Selection.activeGameObject = root;
                view.RefreshSelection();
                Assert.That(list.selectedIndex, Is.Not.EqualTo(childIndex));

                list.SetSelection(childIndex);
                Assert.That(Selection.activeGameObject, Is.EqualTo(child),
                    "Choosing a Scene row should select that GameObject in Unity.");

                view.SelectHierarchyRoot(root);
                Assert.That(Selection.activeGameObject, Is.EqualTo(root),
                    "Choosing a hierarchy root should select that GameObject in Unity.");
                Assert.That(host.Q<Label>(className: "scene-detail-name").text,
                    Is.EqualTo(root.name),
                    "The selected hierarchy object should appear in Details.");
            }
            finally
            {
                view.Deactivate();
                Selection.activeGameObject = null;
                Object.DestroyImmediate(root);
            }
        }
    }
}
