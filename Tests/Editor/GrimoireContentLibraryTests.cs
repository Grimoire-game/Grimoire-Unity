using Grimoire.PluginV2.Editor;
using NUnit.Framework;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Grimoire.PluginV2.Tests
{
    public class GrimoireContentLibraryTests
    {
        private readonly List<GrimoireObjectAsset> _assets = new List<GrimoireObjectAsset>();

        private GrimoireObjectAsset BindingTarget(string id, string key)
        {
            var asset = ScriptableObject.CreateInstance<GrimoireObjectAsset>();
            asset.SetData("game", new GrimoireObjectSnapshot { ObjectId = id, ObjectKey = key }, new List<GrimoireLinkedField>());
            _assets.Add(asset);
            return asset;
        }

        [TearDown]
        public void DestroyTestAssets()
        {
            foreach (var asset in _assets) Object.DestroyImmediate(asset);
            _assets.Clear();
        }

        [Test]
        public void FullSyncIgnoresUnassignedSceneAndPrefabLinksUntilBound()
        {
            var sceneObject = new GameObject("Interactable");
            var prefabPath = AssetDatabase.GenerateUniqueAssetPath("Assets/GrimoireSyncPlaceholder.prefab");
            try
            {
                var link = sceneObject.AddComponent<GrimoireObjectLink>();
                var prefab = PrefabUtility.SaveAsPrefabAsset(sceneObject, prefabPath);
                var prefabLink = prefab.GetComponent<GrimoireObjectLink>();
                var unassigned = GrimoireSyncEverything.CollectObjectLinks();
                CollectionAssert.DoesNotContain(unassigned, link);
                CollectionAssert.DoesNotContain(unassigned, prefabLink);

                var selected = BindingTarget("object-uuid", "");
                Assert.AreSame(link, GrimoireContentLibraryView.ApplySceneBinding(sceneObject, selected));
                Assert.IsTrue(link.IsLinked);
                Assert.AreEqual(1, sceneObject.GetComponents<GrimoireObjectLink>().Length);
                prefabLink.ObjectKey = "house/diary";
                var assigned = GrimoireSyncEverything.CollectObjectLinks();
                CollectionAssert.Contains(assigned, link);
                CollectionAssert.Contains(assigned, prefabLink);
            }
            finally
            {
                AssetDatabase.DeleteAsset(prefabPath);
                Object.DestroyImmediate(sceneObject);
            }
        }

        [Test]
        public void EmptyLinkCanBeReusedAndRelinkedWithoutCarryingOverTheOldObject()
        {
            var mom = new GameObject("Mom");
            try
            {
                var link = mom.AddComponent<GrimoireObjectLink>();
                link.SyncRotation = false;
                Assert.AreSame(link, GrimoireContentLibraryView.ApplySceneBinding(mom, BindingTarget("old", "")));
                link.VersionKey = "old-version-key";
                link.ApiSnapshot.Fields.Add(new GrimoireCachedField { FieldId = "old-field" });
                link.RememberNestedSnapshot(new GrimoireObjectSnapshot { ObjectId = "old-reference" });
                var next = BindingTarget("mother", "");
                Assert.AreSame(link, GrimoireContentLibraryView.ApplySceneBinding(mom, next));
                Assert.AreEqual("mother", link.CachedObjectId);
                Assert.AreSame(next, link.ObjectAsset);
                Assert.AreNotSame(next.Snapshot, link.ApiSnapshot);
                Assert.IsEmpty(link.VersionKey);
                Assert.IsEmpty(link.NestedSnapshots);
                Assert.IsFalse(link.SyncRotation);
                Assert.AreEqual(1, mom.GetComponents<GrimoireObjectLink>().Length);
            }
            finally { Object.DestroyImmediate(mom); }
        }

        [Test]
        public void RemovingAnOptionalLinkKeepsItsGameObjectAndSupportsUndo()
        {
            var mom = new GameObject("Mom");
            try
            {
                var link = GrimoireContentLibraryView.ApplySceneBinding(mom, BindingTarget("mother", "house/npc_mother"));
                Undo.IncrementCurrentGroup();
                Assert.IsFalse(GrimoireContentLibraryView.RemoveSceneLink(link));
                Assert.IsNull(mom.GetComponent<GrimoireObjectLink>());
                Undo.PerformUndo();
                Assert.AreEqual("mother", mom.GetComponent<GrimoireObjectLink>().CachedObjectId);
            }
            finally { Object.DestroyImmediate(mom); }
        }

        [Test]
        public void UnlinkingARequiredComponentLeavesItAvailableForAnotherObject()
        {
            var mom = new GameObject("Mom");
            try
            {
                mom.AddComponent<RequiresObjectLinkForBindingTest>();
                var link = GrimoireContentLibraryView.ApplySceneBinding(mom, BindingTarget("other", "wrong"));
                Assert.IsTrue(GrimoireContentLibraryView.RemoveSceneLink(link));
                Assert.AreSame(link, mom.GetComponent<GrimoireObjectLink>());
                Assert.IsEmpty(link.CachedObjectId);
                Assert.IsFalse(link.HasKey);
                Assert.IsFalse(link.HasSnapshot);
                Assert.AreSame(link, GrimoireContentLibraryView.ApplySceneBinding(mom, BindingTarget("mother", "mom")));
                Assert.AreEqual("mother", link.CachedObjectId);
            }
            finally { Object.DestroyImmediate(mom); }
        }

        [TestCase(false, null, null, "Missing")]
        [TestCase(true, null, "2026-11-22T17:00:00Z", "Unknown")]
        [TestCase(true, "2026-11-22T17:00:00Z", null, "Unknown")]
        [TestCase(true, "2026-11-22T17:00:00Z", "2026-11-22T18:00:00.000+01:00", "Current")]
        [TestCase(true, "2026-11-22T17:00:00Z", "2026-11-22T17:00:00.000001Z", "Changed")]
        public void UpdateCheckComparesServerRevisions(bool present, string saved, string listed, string expected)
        {
            Assert.AreEqual(expected, GrimoireSyncChanges.CompareRevision(present, saved, listed).ToString());
        }

        [Test]
        public void ObjectCheckIncludesEveryMatchingLinkAndRecognizesLegacySnapshots()
        {
            var first = new GameObject();
            var second = new GameObject();
            try
            {
                var item = new ObjectSummary { id = "id", code_id = "door", updated_at = "2026-11-22T17:00:00Z" };
                var saved = first.AddComponent<GrimoireObjectLink>();
                saved.ObjectKey = "door";
                saved.CachedObjectId = "other";
                Assert.IsFalse(GrimoireSyncEverything.MatchesObject(saved, item));
                saved.CachedObjectId = item.id;
                saved.ApiSnapshot.ObjectId = item.id;
                saved.ApiSnapshot.SyncedSourceRevision = item.updated_at;
                var legacy = second.AddComponent<GrimoireObjectLink>();
                legacy.ObjectKey = "Door";
                legacy.ApiSnapshot.ObjectId = item.id;
                Assert.IsTrue(GrimoireSyncEverything.MatchesObject(legacy, item));
                Assert.AreEqual(GrimoireSyncChanges.Revision.Unknown,
                    GrimoireSyncChanges.ObjectRevision(item, new[] { legacy, saved }));
                legacy.ApiSnapshot.SyncedSourceRevision = item.updated_at;
                Assert.AreEqual(GrimoireSyncChanges.Revision.Current,
                    GrimoireSyncChanges.ObjectRevision(item, new[] { saved, legacy }));
            }
            finally
            {
                Object.DestroyImmediate(first);
                Object.DestroyImmediate(second);
            }
        }

        [Test]
        public void SyncOneVariableReplacesOnlyItsElementsAndPreservesTheFullSyncTimestamp()
        {
            var library = ScriptableObject.CreateInstance<GrimoireVariableLibrary>();
            GrimoireVariable Variable(string id, string element) => new GrimoireVariable(id, id, "type", "", "", "",
                new List<GrimoireVariableElement> { new GrimoireVariableElement(element, element, "", null, "") });
            try
            {
                library.SetSyncedData("game", new List<GrimoireVariable> { Variable("a", "old"), Variable("b", "keep") });
                var lastFullSync = library.SyncedAt;
                Assert.IsTrue(library.TryGetElement("old", out _));
                library.SetSyncedVariable("game", Variable("a", "new"));
                library.SetSyncedVariable("game", Variable("c", "added"));
                Assert.IsFalse(library.TryGetElement("old", out _));
                Assert.IsTrue(library.TryGetElement("keep", out _));
                Assert.IsTrue(library.TryGetElement("new", out _));
                Assert.IsTrue(library.TryGetElement("added", out _));
                Assert.AreEqual(lastFullSync, library.SyncedAt);
                Assert.Throws<System.InvalidOperationException>(() => library.SetSyncedVariable("other", Variable("b", "bad")));
            }
            finally { Object.DestroyImmediate(library); }
        }

        [TestCase("OnInteract", "\"OnInteract\"")]
        [TestCase("Ask \"Élodie\"\\trade\nagain", "\"Ask \\\"Élodie\\\"\\\\trade\\nagain\"")]
        public void FunctionCallCodeCopiesTheCallWithTheExactFunctionName(string name, string literal)
        {
            Assert.AreEqual($"GetComponent<Grimoire.PluginV2.GrimoireObjectLink>().TriggerFunction({literal});",
                GrimoireObjectLinkEditor.FunctionCallCode(name));
        }

        [TestCase("Objects", "Characters/Heroes", "Objects/Characters/Heroes")]
        [TestCase("Dialogs", "Dialogs\\Quest\\Intro", "Dialogs/Quest/Intro")]
        [TestCase("Variables", "", "Variables/Unfiled")]
        [TestCase("Objects", "../Characters//Heroes", "Objects/Characters/Heroes")]
        public void Folder_NormalizesRemotePaths(string root, string path, string expected)
        {
            Assert.AreEqual(expected, GrimoireContentLibraryWindow.Folder(root, path));
        }

        [Test]
        public void FolderNames_ResolveNestedIdsByContentType()
        {
            var paths = GrimoireContentLibraryView.CreateFolderPathMap(new[]
            {
                new GameFolderSection
                {
                    type = "library",
                    folders = new[]
                    {
                        new GameFolderNode
                        {
                            id = "1776458565530", name = "Characters",
                            subfolder = new[] { new GameFolderNode { id = "1776462141860", name = "Heroes" } }
                        }
                    }
                },
                new GameFolderSection
                {
                    type = "dialogs",
                    folders = new[] { new GameFolderNode { id = "1776458565530", name = "Main story" } }
                }
            });

            Assert.AreEqual("Characters/Heroes", paths["Objects:1776462141860"]);
            Assert.AreEqual("Main story", paths["Dialogs:1776458565530"]);
        }
    }

    [RequireComponent(typeof(GrimoireObjectLink))]
    internal class RequiresObjectLinkForBindingTest : MonoBehaviour { }
}
