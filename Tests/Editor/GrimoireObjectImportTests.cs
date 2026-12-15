using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Grimoire.PluginV2.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Grimoire.PluginV2.Tests
{
    public class GrimoireObjectImportTests
    {
        private string _game;
        private string _prefab;
        private GameObject _first, _second;

        [SetUp]
        public void SetUp() => _game = Guid.NewGuid().ToString("N");

        [TearDown]
        public void TearDown()
        {
            if (_first) Object.DestroyImmediate(_first);
            if (_second) Object.DestroyImmediate(_second);
            if (_prefab != null) AssetDatabase.DeleteAsset(_prefab);
            foreach (var asset in GrimoireObjectImporter.FindAll(_game).ToArray())
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            GrimoireObjectCache.Clear();
        }

        [Test]
        public async Task DirectoryIncludesUnlinkedObjectsAcrossPages()
        {
            var offsets = new List<int>();
            var result = await GrimoireObjectImporter.ListAllAsync((size, offset) =>
            {
                offsets.Add(offset);
                var count = offset == 0 ? size : 1;
                return Task.FromResult(ApiResult<ObjectSummary[]>.Ok(Enumerable.Range(offset, count)
                    .Select(n => new ObjectSummary { id = n.ToString() }).ToArray()));
            }, () => false);
            Assert.IsTrue(result.Success);
            CollectionAssert.AreEqual(new[] { 0, 50 }, offsets);
            Assert.AreEqual(51, result.Data.Count);
        }

        [Test]
        public async Task RenamedObjectUpdatesTheSameMovedAssetAndExistingPrefabWithIndependentOverrides()
        {
            var root = new ObjectSummary { id = "diary", code_id = "diary", name = "Diary" };
            var other = new ObjectSummary { id = "page", code_id = "page", name = "Diary" };
            var items = new[] { root, other };
            var calls = new List<string>();
            var value = "Original";
            Task<ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>> Load(string id)
            {
                calls.Add(id);
                var item = items.First(i => i.id == id);
                var source = new ObjectViewDocument
                {
                    @object = item,
                    sections = new[] { new ViewSection { fields = new[] { new ViewField
                    {
                        id = "text", label = "Text", kind = "text", plain = value,
                        hints = new FieldHints { game_engine_editable = true },
                        values = new[] { new ViewValue { plain = value } }
                    } } } }
                };
                var snapshot = GrimoireObjectSnapshotMapper.FromDocument(source);
                snapshot.SetLocalizedName("nl", "Dagboek");
                snapshot.Fields.Add(new GrimoireCachedField
                {
                    FieldId = "related", Kind = "reference", FieldType = "glossaryItem",
                    References = { new GrimoireObjectRef { Kind = "object", Id = id == root.id ? other.id : root.id } }
                });
                return Task.FromResult(ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>.Ok(
                    new GrimoireLocalizedObjectLoader.LoadedObject { Source = source, Snapshot = snapshot }));
            }
            Task Sync() => GrimoireObjectImporter.ImportAsync(_game, items, Load, (_, __) => false,
                error => Assert.Fail(error), warning => Assert.Fail(warning));

            await Sync();
            var assets = GrimoireObjectImporter.FindAll(_game).ToDictionary(a => a.ObjectId);
            Assert.AreEqual(2, assets.Count);
            var asset = assets[root.id];
            Assert.AreSame(assets[other.id], asset.References.Single());
            Assert.AreSame(asset, assets[other.id].References.Single());
            var path = AssetDatabase.GetAssetPath(asset);
            var guid = AssetDatabase.AssetPathToGUID(path);
            _first = new GameObject("Diary instance");
            var first = GrimoireContentLibraryView.ApplySceneBinding(_first, asset);
            Assert.IsTrue(first.SetFieldValue("text", "Mine"));
            _prefab = AssetDatabase.GenerateUniqueAssetPath("Assets/GrimoireImportTest.prefab");
            PrefabUtility.SaveAsPrefabAsset(_first, _prefab);
            _second = new GameObject("Second diary");
            var second = GrimoireContentLibraryView.ApplySceneBinding(_second, asset);
            Assert.AreEqual("Original", second.LinkedFields.Single().LocalValue);

            var moved = AssetDatabase.GenerateUniqueAssetPath("Assets/MovedGrimoireObject.asset");
            Assert.IsEmpty(AssetDatabase.MoveAsset(path, moved));
            root.name = "Journal";
            root.code_id = "journal";
            value = "Revised";
            await Sync();
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(moved));
            Assert.AreSame(asset, first.ObjectAsset);
            Assert.AreEqual("journal", first.ObjectKey);
            Assert.AreEqual("Revised", second.LinkedFields.Single().LocalValue);
            Assert.AreEqual("Mine", first.LinkedFields.Single().LocalValue);
            Assert.AreEqual("Revised", first.LinkedFields.Single().GrimoireValue);
            Assert.AreEqual("Dagboek", first.ApiSnapshot.GetDisplayName("nl"));
            Assert.AreEqual(1, first.NestedSnapshots.Count);
            var persisted = AssetDatabase.LoadAssetAtPath<GameObject>(_prefab).GetComponent<GrimoireObjectLink>();
            Assert.AreSame(asset, persisted.ObjectAsset);
            Assert.AreEqual("Journal", persisted.ApiSnapshot.Name);
            Assert.AreEqual("Mine", persisted.LinkedFields.Single().LocalValue);
            Assert.AreEqual(2, GrimoireObjectImporter.FindAll(_game).Count());
            CollectionAssert.AreEqual(new[] { "diary", "page", "diary", "page" }, calls);

            root.name = "Cancelled edit";
            await GrimoireObjectImporter.ImportAsync(_game, items, Load, (_, fraction) => fraction == 1f,
                error => Assert.Fail(error), warning => Assert.Fail(warning));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(moved));
            Assert.AreEqual("Journal", asset.DisplayName);
            var failures = new List<string>();
            await GrimoireObjectImporter.ImportAsync(_game, new[] { root }, id => Task.FromResult(
                ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>.Fail("Unavailable")), (_, __) => false,
                failures.Add, warning => Assert.Fail(warning));
            Assert.AreEqual(1, failures.Count);
            Assert.AreEqual("Journal", asset.DisplayName);
        }
    }
}
