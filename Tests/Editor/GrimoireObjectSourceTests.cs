using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Grimoire.PluginV2;
using Grimoire.PluginV2.Editor;
using NUnit.Framework;
using UnityEngine;

namespace Grimoire.PluginV2.Tests
{
    public class GrimoireObjectSourceTests
    {
        private GameObject _object;
        private GrimoireObjectLink _link;
        private GrimoireObjectSourceSettings _settings;

        [SetUp]
        public void SetUp()
        {
            FakeRuntime.Values.Clear();
            FakeLogic.LastKey = null;
            FakeLogic.LastFunction = null;
            GrimoireVersionObjectAdapter.SetTestSources(
                new Dictionary<string, object>
                {
                    ["characters/aragorn"] = new FakeItem
                    {
                        Health = 42, Enabled = true, friend_id = "characters/legolas",
                        Mood = new FakeVariableElement { Id = "mood-happy", Name = "Happy" },
                        Tags = new[] { "hero", "ranger" },
                        Title = new TranslationKey(),
                    },
                    ["characters/legolas"] = new FakeItem { Health = 20, Enabled = true },
                },
                typeof(FakeRuntime), typeof(FakeLogic));
            _settings = ScriptableObject.CreateInstance<GrimoireObjectSourceSettings>();
            GrimoireObjectSources.Settings = _settings;
            _object = new GameObject("Grimoire source test");
            _link = _object.AddComponent<GrimoireObjectLink>();
            _link.ObjectKey = "characters/aragorn";
            var snapshot = new GrimoireObjectSnapshot { ObjectId = "api-1", ObjectKey = _link.ObjectKey, Name = "Aragorn" };
            snapshot.Fields.Add(new GrimoireCachedField
            {
                FieldId = "api-health-id", Label = "Health", Kind = "number", Value = "10",
            });
            _link.ReplaceSnapshot(snapshot);
        }

        [TearDown]
        public void TearDown()
        {
            UnityEngine.Object.DestroyImmediate(_object);
            UnityEngine.Object.DestroyImmediate(_settings);
            GrimoireObjectSources.Settings = null;
            GrimoireVersionObjectAdapter.ResetForTests();
            GrimoireObjectCache.Loader = null;
            GrimoireObjectCache.Clear();
        }

        [Test]
        public void EmptyChecksRecurseIntoListsAndArrays()
        {
            var empty = new List<object> { null, new[] { " <br> ", "<p>&#160;&nbsp;</p>" }, Array.Empty<int>() };
            Assert.IsTrue(GrimoireObjectLogic.ValueIsEmpty(empty));
            foreach (var present in new object[] { 0, false, new object(), "<p>Hello</p>" })
                Assert.IsFalse(GrimoireObjectLogic.ValueIsEmpty(new object[] { empty, present }));
        }

        [TestCase("number", "", true)]
        [TestCase("number", "0", false)]
        [TestCase("boolean", "false", false)]
        [TestCase("text", "<p></p><br>&nbsp;&#160;", true)]
        [TestCase("text", "<p>text</p>", false)]
        [TestCase("reference", "", true)]
        [TestCase("reference", "item-id", false)]
        public void ConnectedFunctionEmptyChecksReadOnlyTheLeftField(string kind, string value, bool empty)
        {
            var snapshot = _link.ApiSnapshot;
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "input", Kind = kind, Value = value });
            var marker = new GrimoireCachedField { FieldId = "matched", Kind = "text" };
            snapshot.Fields.Add(marker);
            snapshot.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
                ""version"":5, ""functions"":[{""name"":""Check"", ""steps"":[{
                    ""conditions"":[{""terms"":[{
                        ""left"":{""kind"":""field"",""value"":""input""}, ""op"":""is_empty"",
                        ""right"":{""kind"":""objectField"",""objectId"":""missing"",""value"":""unused""}
                    }]}],
                    ""sets"":[{""left"":{""kind"":""field"",""value"":""matched""}, ""op"":""equal"",
                        ""right"":{""kind"":""string"",""value"":""yes""}}]
                }]}]}");
            var fn = snapshot.Logic.functions[0];
            var term = fn.steps[0].conditions[0].terms[0];
            CollectionAssert.IsEmpty(snapshot.LogicObjectIds());
            Assert.IsTrue(_link.TriggerFunction("Check"));
            Assert.AreEqual(empty ? "yes" : "", marker.Value);

            marker.Value = "";
            term.op = "is_not_empty";
            term.right.kind = "variable";
            var dependencies = new GrimoireLogicDependencies();
            dependencies.Include(snapshot, fn);
            Assert.IsFalse(dependencies.UsesVariables);
            Assert.IsTrue(_link.TriggerFunction("Check"));
            Assert.AreEqual(empty ? "" : "yes", marker.Value);
        }

        [Test]
        public void ProjectSourceSwitchesReadsWithoutChangingGameCall()
        {
            Assert.IsTrue(_link.TryGetNumber("Health", out var connected));
            Assert.AreEqual(10, connected);

            _settings.DefaultSource = GrimoireObjectDataSource.VersionDatabase;
            Assert.IsTrue(_link.TryGetNumber("Health", out var version));
            Assert.AreEqual(42, version);
            Assert.IsTrue(_link.TryGetNumber("api-health-id", out var sameFieldByApiId));
            Assert.AreEqual(42, sameFieldByApiId);
            Assert.AreEqual("characters/aragorn", _link.Snapshot.ObjectKey);

            _link.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
            Assert.IsTrue(_link.TryGetNumber("Health", out var overridden));
            Assert.AreEqual(10, overridden);
        }

        [Test]
        public void VersionReadsReferencesAndWritesThroughSameLink()
        {
            _settings.DefaultSource = GrimoireObjectDataSource.VersionDatabase;
            var references = _link.GetReferences("friend");
            Assert.AreEqual(1, references.Count);
            Assert.AreEqual("characters/legolas", references[0].CodeId);
            Assert.IsTrue(_link.TryGetReferencedObject("friend", 0, out var friend));
            Assert.IsTrue(friend.TryGetNumber("Health", out var health));
            Assert.AreEqual(20, health);

            Assert.IsTrue(_link.SetFieldValue("Health", 47d));
            Assert.IsTrue(_link.TryGetNumber("Health", out var changed));
            Assert.AreEqual(47, changed);
            Assert.AreEqual(47, FakeRuntime.Values["characters/aragorn:Health"]);
            FakeRuntime.SetNumber("characters/aragorn", "Health", 52);
            Assert.IsTrue(_link.TryGetNumber("Health", out var externalChange));
            Assert.AreEqual(52, externalChange);
        }

        [Test]
        public void LocalLinkDeviationOverridesVersionValue()
        {
            _settings.DefaultSource = GrimoireObjectDataSource.VersionDatabase;
            _link.ReplaceLinkedFields(new List<GrimoireLinkedField>
            {
                new GrimoireLinkedField
                {
                    FieldId = "api-health-id", Label = "Health", GrimoireValue = "10", LocalValue = "15",
                },
            });
            Assert.IsTrue(_link.TryGetNumber("Health", out var value));
            Assert.AreEqual(15, value);
        }

        [Test]
        public void VersionVariableElementUsesSameLookupMethod()
        {
            _settings.DefaultSource = GrimoireObjectDataSource.VersionDatabase;
            Assert.IsTrue(_link.TryGetVariableElement("Mood", out var element));
            Assert.AreEqual("mood-happy", element.Id);
            Assert.AreEqual("Happy", element.Name);
            Assert.IsTrue(_link.Snapshot.TryGetField("Tags", out var tags));
            CollectionAssert.AreEqual(new[] { "hero", "ranger" }, tags.Values);
        }

        [Test]
        public void VersionDisplayTextUsesRequestedLanguage()
        {
            _settings.DefaultSource = GrimoireObjectDataSource.VersionDatabase;
            Assert.IsTrue(_link.TryGetDisplayString("Title", out var dutch, "nl"));
            Assert.AreEqual("Held", dutch);
            Assert.IsTrue(_link.SetFieldValue("Title", "Local title"));
            Assert.IsTrue(_link.TryGetDisplayString("Title", out var local, "nl"));
            Assert.AreEqual("Local title", local);
        }

        [Test]
        public void ManualAliasKeepsGameCallStableWhenExportRenamesField()
        {
            _settings.DefaultSource = GrimoireObjectDataSource.VersionDatabase;
            _link.VersionFieldAliases.Add(new GrimoireVersionFieldAlias
            {
                ApiField = "hitPoints", VersionField = "Health",
            });
            Assert.IsTrue(_link.TryGetNumber("hitPoints", out var value));
            Assert.AreEqual(42, value);
        }

        [Test]
        public async Task LinkRefreshSavesLogicTargetsForOfflineUseAndPrunesRemovedSteps()
        {
            var root = new GrimoireLocalizedObjectLoader.LoadedObject
            {
                Source = new ObjectViewDocument { @object = new ObjectSummary { id = "door" } },
                Snapshot = new GrimoireObjectSnapshot { ObjectId = "door" },
            };
            root.Snapshot.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
              ""version"":2,""functions"":[{""name"":""OnInteract"",""steps"":[
                {""depth"":0},
                {""depth"":1,""conditions"":[{""terms"":[{
                  ""left"":{""kind"":""objectField"",""objectId"":""red"",""value"":""ready""},""op"":""equal"",
                  ""right"":{""kind"":""objectField"",""objectId"":""quest"",""value"":""ready""}}]}],
                 ""sets"":[{""left"":{""kind"":""objectField"",""objectId"":""objective"",""value"":""complete""},
                   ""op"":""equal"",""right"":{""kind"":""boolean"",""value"":""true""}},
                  {""left"":{""kind"":""objectField"",""objectId"":""quest"",""value"":""complete""},
                   ""op"":""equal"",""right"":{""kind"":""objectField"",""objectId"":""objective"",""value"":""complete""}}]}
              ]}]}");
            var calls = new List<string>();
            var targetsMayFinish = new TaskCompletionSource<bool>();
            var loading = GrimoireLocalizedObjectLoader.LoadWithTargetsAsync("door", async (id, includeLogic) =>
            {
                calls.Add(id);
                Assert.AreEqual(id == "door", includeLogic, "Only the receiver needs its own functions loaded.");
                if (includeLogic) return ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>.Ok(root);
                await targetsMayFinish.Task;
                var target = new GrimoireObjectSnapshot { ObjectId = id };
                target.Fields.Add(new GrimoireCachedField { FieldId = "ready", Kind = "boolean", Value = "true" });
                target.Fields.Add(new GrimoireCachedField { FieldId = "complete", Kind = "boolean", Value = "false" });
                return ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>.Ok(
                    new GrimoireLocalizedObjectLoader.LoadedObject { Snapshot = target });
            });
            var started = calls.ToArray();
            targetsMayFinish.SetResult(true);
            var loaded = await loading;
            CollectionAssert.AreEquivalent(new[] { "door", "red", "quest", "objective" }, started,
                "Independent targets should start before the first target finishes.");
            GrimoireLinkedFieldStore.ApplyLoadedObject(_link, loaded.Data, preserveLocalEdits: true, clone: true);
            Assert.AreEqual(3, _link.NestedSnapshots.Count);

            var saved = JsonUtility.ToJson(_link);
            _link.ClearSnapshot();
            GrimoireObjectCache.Clear();
            JsonUtility.FromJsonOverwrite(saved, _link);
            _link.ReplaceSnapshot(_link.ApiSnapshot);
            Assert.AreEqual(3, _link.NestedSnapshots.Count);
            Assert.IsTrue(_link.TriggerFunction("OnInteract"));
            foreach (var id in new[] { "objective", "quest" })
            {
                Assert.IsTrue(GrimoireObjectCache.TryGet(id, out var target));
                Assert.IsTrue(target.TryGetBool("complete", out var done) && done);
            }
            _link.ReplaceSnapshot(new GrimoireObjectSnapshot { ObjectId = "door" });
            Assert.IsEmpty(_link.NestedSnapshots);
        }

        [Test]
        public async Task SingleLinkRefreshReportsAnUnavailableLogicTarget()
        {
            var root = new GrimoireLocalizedObjectLoader.LoadedObject
            {
                Snapshot = new GrimoireObjectSnapshot { ObjectId = "door" },
            };
            root.Snapshot.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
              ""version"":2,""functions"":[{""steps"":[{""sets"":[{
                ""left"":{""kind"":""objectField"",""objectId"":""objective"",""value"":""complete""},
                ""op"":""equal"",""right"":{""kind"":""boolean"",""value"":""true""}}]}]}]}");
            var result = await GrimoireLocalizedObjectLoader.LoadWithTargetsAsync("door", (id, _) =>
                Task.FromResult(id == "door" ? ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>.Ok(root) :
                    ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>.Fail("Not found", "not_found", 404)));
            Assert.IsFalse(result.Success);
            Assert.AreEqual(404, result.HttpStatus);
            StringAssert.Contains("objective", result.Error);
            Assert.IsNull(result.Data);
        }

        [Test]
        public async Task PrefetchLoadsObjectReferencesAndSkipsDialogs()
        {
            var requested = new List<string>();
            GrimoireObjectCache.Loader = new RecordingLoader(requested);
            _link.ApiSnapshot.Fields.Add(new GrimoireCachedField
            {
                FieldId = "dialogue",
                FieldType = "dialog",
                Kind = "reference",
                References =
                {
                    new GrimoireObjectRef
                    {
                        Id = "dialog-1",
                        Name = "bookcase Dialog",
                        Kind = "dialog",
                    },
                },
            });
            _link.ApiSnapshot.Fields.Add(new GrimoireCachedField
            {
                FieldId = "inventory",
                FieldType = "glossaryItem",
                Kind = "reference",
                References =
                {
                    new GrimoireObjectRef { Id = "item-1", Name = "Book", Kind = "object" },
                },
            });

            _link.ApiSnapshot.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
              ""version"":2,""functions"":[{""steps"":[{""sets"":[
                {""left"":{""kind"":""objectField"",""objectId"":""objective""},
                 ""right"":{""kind"":""objectField"",""objectId"":""item-1""}},
                {""left"":{""kind"":""objectField"",""objectId"":""api-1""},
                 ""right"":{""kind"":""string"",""value"":""other""}}]}]}]}");
            await _link.PrefetchReferencesAsync();

            CollectionAssert.AreEqual(new[] { "item-1", "objective" }, requested);
            Assert.IsNull(await _link.GetReferencedObjectAsync(
                _link.ApiSnapshot.Fields[1].References[0]));
        }

        [Test]
        public void MissingVersionKeyDoesNotSilentlyUseApiSnapshot()
        {
            _link.DataSource = GrimoireObjectLinkSource.VersionDatabase;
            _link.VersionKey = "missing/key";
            Assert.IsFalse(_link.TryGetNumber("Health", out _));
            Assert.IsFalse(_link.HasSnapshot);
            Assert.IsNotNull(_link.ApiSnapshot);
        }

        [Test]
        public void ExplicitVersionKeyCanDifferFromConnectedObjectKey()
        {
            _link.DataSource = GrimoireObjectLinkSource.VersionDatabase;
            _link.VersionKey = "characters/legolas";
            Assert.IsTrue(_link.TryGetNumber("Health", out var value));
            Assert.AreEqual(20, value);
            Assert.AreEqual("characters/aragorn", _link.ObjectKey);
        }

        [Test]
        public void FunctionCallUsesSelectedVersionAndFiresCommonEvent()
        {
            _settings.DefaultSource = GrimoireObjectDataSource.VersionDatabase;
            string observed = null;
            Action<GrimoireObjectLink, string> handler = (link, name) => observed = name;
            GrimoireObjectLink.FunctionTriggered += handler;
            try
            {
                Assert.IsTrue(_link.TriggerFunction("OnOpen"));
                Assert.AreEqual("characters/aragorn", FakeLogic.LastKey);
                Assert.AreEqual("OnOpen", FakeLogic.LastFunction);
                Assert.AreEqual("OnOpen", observed);
            }
            finally { GrimoireObjectLink.FunctionTriggered -= handler; }
        }

        private sealed class RecordingLoader : IGrimoireObjectLoader
        {
            private readonly List<string> _requested;

            public RecordingLoader(List<string> requested)
            {
                _requested = requested;
            }

            public Task<GrimoireObjectSnapshot> LoadAsync(string objectId, string objectKey)
            {
                _requested.Add(objectId);
                return Task.FromResult(new GrimoireObjectSnapshot { ObjectId = objectId, Name = objectKey });
            }
        }

        private sealed class FakeItem
        {
            public double Health;
            public bool Enabled;
            public string friend_id;
            public FakeVariableElement Mood;
            public string[] Tags;
            public TranslationKey Title;
        }

        private sealed class TranslationKey
        {
            public string this[string language] => language == "nl" ? "Held" : "Hero";
            public override string ToString() => "Hero";
        }

        private abstract class VariableElement
        {
            public string Id { get; set; }
            public string Name { get; set; }
        }

        private sealed class FakeVariableElement : VariableElement { }

        private static class FakeRuntime
        {
            public static readonly Dictionary<string, double> Values = new Dictionary<string, double>();
            public static bool TryGetNumber(string key, string field, out double value) =>
                Values.TryGetValue(key + ":" + field, out value);
            public static void SetNumber(string key, string field, double value) =>
                Values[key + ":" + field] = value;
        }

        private static class FakeLogic
        {
            public static string LastKey;
            public static string LastFunction;
            public static void TriggerFunction(string key, string function)
            {
                LastKey = key;
                LastFunction = function;
            }
        }
    }
}
