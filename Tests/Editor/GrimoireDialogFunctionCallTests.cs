using System.Collections.Generic;
using System.Threading.Tasks;
using Grimoire.PluginV2.Editor;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;

namespace Grimoire.PluginV2.Tests
{
    public class GrimoireDialogFunctionCallTests
    {
        private readonly Dictionary<string, GrimoireDialogAsset> _dialogs = new Dictionary<string, GrimoireDialogAsset>();
        private GameObject _host;
        private GrimoireDialogPlayer _player;
        private GrimoireObjectSnapshot _npc;
        private GrimoireObjectSnapshot _bag;

        [SetUp]
        public void SetUp()
        {
            GrimoireObjectCache.Clear();
            _host = new GameObject("Function call test");
            _player = _host.AddComponent<GrimoireDialogPlayer>();
            _player.warnAboutMissingObjects = false;
            _npc = new GrimoireObjectSnapshot { ObjectId = "npc" };
            _npc.Fields.Add(new GrimoireCachedField { FieldId = "greeting", FieldType = "dialog", Value = "old" });
            _npc.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
                ""version"":4,""functions"":[
                {""name"":""OnInteract"",""steps"":[{""dialogs"":[{""id"":""intro"",""start"":""entry""},{""field"":""greeting""}],
                 ""sets"":[{""left"":{""kind"":""objectField"",""objectId"":""bag"",""value"":""items""},""op"":""add"",
                           ""right"":{""kind"":""string"",""value"":""coin""}}]}]},
                {""name"":""Nested"",""steps"":[{""dialogs"":[{""id"":""inner""}]}]},
                {""name"":""Broken"",""error"":""Cycle"",""steps"":[]}] }");
            _bag = new GrimoireObjectSnapshot { ObjectId = "bag" };
            _bag.Fields.Add(new GrimoireCachedField { FieldId = "items", FieldType = "objectList", Multiple = true });
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_host);
            foreach (var dialog in _dialogs.Values) Object.DestroyImmediate(dialog);
            _dialogs.Clear();
            GrimoireObjectCache.Clear();
        }

        private List<DialogNodeDto> ImportGraph(string id, string nodes)
        {
            var graph = JsonConvert.DeserializeObject<DialogDataDto>("{\"nodes\":[" + nodes + "]}");
            var source = GrimoireDialogImporter.NormalizeNodes(graph, out var start);
            var asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            asset.SetImportedData(id, id, id, "", "game", "", "none", start, null,
                GrimoireDialogImporter.BuildNodes(source, "none", "game", new Dictionary<string, StringResource>()));
            _dialogs.Add(id, asset);
            return source;
        }

        private async Task Prepare()
        {
            var calls = new GrimoireDialogCallDependencies(new Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject>(),
                (id, logic) =>
                {
                    Assert.AreEqual(id == "npc", logic);
                    return Task.FromResult(ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>.Ok(
                        new GrimoireLocalizedObjectLoader.LoadedObject { IncludesLogic = logic, Snapshot = id == "npc" ? _npc : _bag }));
                });
            var graphs = new Dictionary<string, string>
            {
                ["caller"] = @"{'node_identifier':'call','type':'function-call','functionCall':{'objectId':'npc',
                    'functionName':'onINTERACT()'},'next_dialog':'after','next_dialog_node':'skip'}",
                ["intro"] = @"{'node_identifier':'unused'},{'node_identifier':'entry','type':'function-call',
                    'functionCall':{'objectId':'npc','functionName':'nested'},'next_node':'prompt'},
                    {'node_identifier':'prompt','text':'Hello'}",
                ["after"] = @"{'node_identifier':'unused'},{'node_identifier':'skip','type':'function-call',
                    'functionCall':{'objectId':'npc','functionName':'Missing'},'next_node':'error'},
                    {'node_identifier':'error','type':'function-call','functionCall':{'objectId':'npc','functionName':'Broken'},
                    'next_node':'done'},{'node_identifier':'done'}",
                ["inner"] = "{'node_identifier':'inner-line','type':'end-text','text':'Nested'}",
                ["old"] = "{'node_identifier':'old-line'}",
            };
            foreach (var graph in graphs)
            {
                var nodes = ImportGraph(graph.Key, graph.Value);
                var found = await calls.DiscoverAsync(graph.Key, nodes);
                Assert.IsTrue(found.Success);
                if (graph.Key == "caller") CollectionAssert.AreEquivalent(new[] { "intro", "old" }, found.Data);
            }
            calls.Bind("game", _dialogs, _dialogs);
            // Field-based calls also pick up alternatives imported after the caller.
            ImportGraph("new", "{'node_identifier':'new-line'}");
            Assert.IsTrue(GrimoireDialogCallDependencies.AddDialogFieldChoices(_dialogs["caller"],
                new List<GrimoireDialogAsset> { _dialogs["new"] }));
            _dialogs["caller"].SetLinkedDialogs(new List<GrimoireDialogAsset> { _dialogs["after"] });
        }

        [Test]
        public async Task ImportedCallsWaitForNestedDialogsAndResumeAtExternalNode()
        {
            await Prepare();
            var shown = new List<string>();
            _player.OnLine.AddListener(line => shown.Add(line.NodeId));
            _player.StartDialog(_dialogs["caller"]);
            Assert.AreEqual("inner-line", _player.CurrentLine.NodeId);
            Assert.IsTrue(GrimoireObjectCache.TryGet("npc", out var live));
            live.SetFieldValue("greeting", "new");
            _player.Next();
            Assert.AreEqual("prompt", _player.CurrentLine.NodeId);
            _player.Next();
            Assert.AreEqual("new-line", _player.CurrentLine.NodeId);
            Assert.IsTrue(GrimoireObjectCache.TryGet("bag", out var bag));
            Assert.IsEmpty(bag.Fields[0].ReferencedIds());
            _player.Next();
            CollectionAssert.AreEqual(new[] { "coin" }, bag.Fields[0].ReferencedIds());
            Assert.IsEmpty(_bag.Fields[0].ReferencedIds());
            CollectionAssert.AreEqual(new[] { "inner-line", "prompt", "new-line", "done" }, shown);
            Assert.AreSame(_dialogs["after"], _player.CurrentDialog);
            _player.Next();
            Assert.AreEqual(GrimoireDialogEndReason.Completed, _player.LastEndReason);
            Assert.IsFalse(_player.IsPlaying);
        }

        [Test]
        public async Task TemplateRefreshUsesResolvedBodyAndTheLiveReceiversFields()
        {
            await Prepare();
            var link = _host.AddComponent<GrimoireObjectLink>();
            link.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
            var live = _npc.Copy();
            live.Logic = new GrimoireObjectLogic { version = 4 };
            live.SetFieldValue("greeting", "new");
            link.ReplaceSnapshot(live);
            Internal.GrimoireDialogObjectResolver.InvalidateSceneScan();

            var completed = new List<string>();
            void OnCompleted(GrimoireObjectLink receiver, string function)
            {
                Assert.AreSame(link, receiver);
                completed.Add(function);
            }
            GrimoireObjectLink.FunctionTriggered += OnCompleted;
            try
            {
                _player.StartDialog(_dialogs["caller"]);
                _player.Next();
                CollectionAssert.AreEqual(new[] { "Nested" }, completed);
                _player.Next();
                Assert.AreEqual("new-line", _player.CurrentLine.NodeId);
                _player.Next();
                CollectionAssert.AreEqual(new[] { "Nested", "OnInteract" }, completed);
                Assert.AreEqual("done", _player.CurrentLine.NodeId);
            }
            finally { GrimoireObjectLink.FunctionTriggered -= OnCompleted; }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task InterruptingNestedDialogDiscardsPendingEffects(bool replace)
        {
            await Prepare();
            _player.StartDialog(_dialogs["caller"]);
            Assert.AreEqual("inner-line", _player.CurrentLine.NodeId);
            if (replace)
            {
                _player.StartDialog(_dialogs["new"]);
                _player.Next();
            }
            else _player.Stop();
            Assert.IsFalse(_player.IsPlaying);
            Assert.IsTrue(GrimoireObjectCache.TryGet("bag", out var bag));
            Assert.IsEmpty(bag.Fields[0].ReferencedIds());
        }
    }
}
