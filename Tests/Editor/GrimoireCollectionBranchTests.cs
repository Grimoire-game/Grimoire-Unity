using System.Collections.Generic;
using System.Threading.Tasks;
using Grimoire.PluginV2.Editor;
using Grimoire.PluginV2.Internal;
using NUnit.Framework;
using UnityEngine;

namespace Grimoire.PluginV2.Tests
{
    public class GrimoireCollectionBranchTests
    {
        private const string Revision = "2026-12-15T12:00:00Z";
        private GrimoireDialogAsset _asset;

        [TearDown]
        public void TearDown()
        {
            if (_asset) Object.DestroyImmediate(_asset);
            GrimoireObjectCache.Clear();
        }

        [TestCase("objectList", "reference", "includes", "item-id", "match")]
        [TestCase("glossaryItem", "reference", "includes", "item-key", "fallback")]
        [TestCase("types", "reference", "includes", "item-id", "match")]
        [TestCase("typesList", "reference", "not_includes", "item-id", "fallback")]
        [TestCase("text", "text", "includes", "a,b", "match")]
        [TestCase("short-text", "text", "includes", "a", "fallback")]
        [TestCase("dictionary", "text", "includes", "room: level 1", "match")]
        [TestCase("dictionary", "text", "not_includes", "no score", "match")]
        [TestCase("dictionary", "empty", "is_empty", "ignored", "match")]
        [TestCase("text", "whitespace", "is_not_empty", "ignored", "fallback")]
        [TestCase("missing", "empty", "is_empty", "", "fallback")]
        [TestCase("missing", "empty", "not_includes", "anything", "fallback")]
        public async Task BranchUsesImportedEntriesAndItsDefaultLink(string type, string kind, string op,
            string needle, string expected)
        {
            var subject = new GrimoireDialogValueRef { source = "object_field", objectId = "obj", fieldId = "field" };
            var condition = new GrimoireDialogNode
            {
                type = GrimoireDialogNodeType.Condition, identifier = "check", conditionSubjectRef = subject,
                next = new GrimoireDialogLink { nextNode = "fallback" },
                conditionBranches = { new GrimoireDialogConditionBranch { op = op, value = GrimoireDialogValue.From(needle),
                    link = new GrimoireDialogLink { nextNode = "match" } } }
            };
            var nodes = new List<GrimoireDialogNode> { condition, new GrimoireDialogNode { identifier = "match" },
                new GrimoireDialogNode { identifier = "fallback" } };
            var field = new ViewField { id = "field", kind = kind == "whitespace" ? "text" : kind,
                multiple = true, hints = new FieldHints { field_type = type } };
            if (kind == "reference") field.values = new[] { new ViewValue { reference = new ReferencePayload {
                id = "item-id", code_id = "item-key", name = "Item", ref_kind = type.StartsWith("types") ? "type" : "object" } } };
            if (kind == "text" || kind == "whitespace") field.values = new[] {
                new ViewValue { plain = "room: level 1: 5", text = new TextPayload { content = kind == "whitespace" ? "   " : "a,b" } },
                new ViewValue { plain = "no score: x", text = new TextPayload { content = "  " } } };
            var doc = new ObjectViewDocument { @object = new ObjectSummary { id = "obj", code_id = "obj_key" },
                sections = new[] { new ViewSection { fields = type == "missing" ? new ViewField[0] : new[] { field } } } };
            var source = GrimoireObjectSnapshotMapper.FromDocument(doc);
            await GrimoireDialogImporter.ResolveObjectFieldsAsync("game", nodes, null, null, id =>
                Task.FromResult(ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>.Ok(
                    new GrimoireLocalizedObjectLoader.LoadedObject { Source = doc, Snapshot = source })));
            _asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            _asset.SetImportedData("dialog", "", "", "", "game", Revision, "", "check", null, nodes);
            var runner = new GrimoireDialogRunner(null);
            Assert.IsTrue(runner.Start(_asset));
            Assert.AreEqual(expected, runner.CurrentNode.identifier);
            var sources = new Dictionary<string, ApiResult<GrimoireObjectSnapshot>> { ["obj"] = ApiResult<GrimoireObjectSnapshot>.Ok(source) };
            Assert.AreEqual(GrimoireSyncChanges.Revision.Current, GrimoireSyncChanges.DialogRevision(_asset, Revision, sources));
            if (kind == "reference")
            {
                source.Fields[0].References.Clear();
                Assert.AreEqual(GrimoireSyncChanges.Revision.Changed, GrimoireSyncChanges.DialogRevision(_asset, Revision, sources));
                GrimoireObjectCache.Register(source);
                condition.conditionBranches[0].op = "is_empty";
                Assert.IsTrue(runner.Start(_asset));
                Assert.AreEqual("match", runner.CurrentNode.identifier, "A session write takes precedence over the imported entries.");
            }
        }

        [Test]
        public void FirstPassingOptionInGraphOrderCanJumpToAnExternalNode()
        {
            var graph = Newtonsoft.Json.JsonConvert.DeserializeObject<DialogDataDto>(@"{'nodes':[
                {'type':'condition','node_identifier':'check','condition':{'subjectRef':{
                  'source':'object_field','objectId':'table','fieldId':'inventory'}},
                 'conditionOptions':[
                    {'operator':'includes','condition_value':'basket','order_index':5,
                     'next_dialog':'other','next_dialog_node':'found'},
                    {'operator':'is_not_empty','condition_value':'','order_index':0,'next_node':'second'}]},
                {'node_identifier':'second'}]}");
            var source = GrimoireDialogImporter.NormalizeNodes(graph, out var start);
            var nodes = GrimoireDialogImporter.BuildNodes(source, "none", "game", new Dictionary<string, StringResource>());
            nodes[0].conditionSubjectRef.hasAuthoredCollection = true;
            nodes[0].conditionSubjectRef.authoredEntries = new List<string> { "basket", "basket" };
            _asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            _asset.SetImportedData("caller", "", "", "", "game", Revision, "", start, null, nodes);
            var other = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            try
            {
                other.SetImportedData("other", "", "", "", "game", Revision, "", "start", null,
                    new List<GrimoireDialogNode> { new GrimoireDialogNode { identifier = "start" },
                        new GrimoireDialogNode { identifier = "found" } });
                _asset.SetLinkedDialogs(new List<GrimoireDialogAsset> { other });
                var runner = new GrimoireDialogRunner(null);
                Assert.IsTrue(runner.Start(_asset));
                Assert.AreSame(other, runner.CurrentDialog);
                Assert.AreEqual("found", runner.CurrentNode.identifier);
            }
            finally { Object.DestroyImmediate(other); }
        }

        [Test]
        public void ResolvedFunctionBodyChangesEvenWhenObjectAndDialogRevisionsStayCurrent()
        {
            _asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            _asset.SetImportedData("dialog", "", "", "", "game", Revision, "", "call", null,
                new List<GrimoireDialogNode> { new GrimoireDialogNode { identifier = "call",
                    type = GrimoireDialogNodeType.FunctionCall, functionCall = new GrimoireDialogFunctionCall {
                        objectId = "obj", functionName = "OnInteract" } } });
            var remote = new GrimoireObjectSnapshot { ObjectId = "obj", SyncedSourceRevision = Revision,
                Logic = new GrimoireObjectLogic { version = 1, functions = new[] {
                    new GrimoireObjectLogic.Function { name = "OnInteract", steps = new[] {
                        new GrimoireObjectLogic.Step { dialogs = new[] { new GrimoireObjectLogic.Dialog { id = "intro" } } } } } } } };
            _asset.SetFunctionObjects(new List<GrimoireObjectSnapshot> { remote.Copy() });
            var sources = new Dictionary<string, ApiResult<GrimoireObjectSnapshot>> { ["obj"] = ApiResult<GrimoireObjectSnapshot>.Ok(remote) };
            Assert.AreEqual(GrimoireSyncChanges.Revision.Current, GrimoireSyncChanges.DialogRevision(_asset, Revision, sources));
            remote.Logic.functions[0].steps[0].dialogs[0].id = "replacement";
            Assert.AreEqual(GrimoireSyncChanges.Revision.Changed, GrimoireSyncChanges.DialogRevision(_asset, Revision, sources));
            _asset.SetFunctionObjects(new List<GrimoireObjectSnapshot> { remote.Copy() });
            Assert.AreEqual(GrimoireSyncChanges.Revision.Current, GrimoireSyncChanges.DialogRevision(_asset, Revision, sources));
        }
    }
}
