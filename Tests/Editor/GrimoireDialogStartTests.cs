using System.Collections.Generic;
using Grimoire.PluginV2.Editor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Grimoire.PluginV2.Tests
{
    public class GrimoireDialogStartTests
    {
        private GameObject _gameObject;
        private GrimoireDialogAsset _asset;

        [TearDown]
        public void TearDown()
        {
            if (_gameObject != null) Object.DestroyImmediate(_gameObject);
            if (_asset != null) Object.DestroyImmediate(_asset);
        }

        [Test]
        public void NestedCallCompletesWithoutSceneReceiverAndRejectsCycles()
        {
            var show = new GrimoireObjectLogic.Function { name = "Show" };
            var target = new GrimoireObjectSnapshot { ObjectId = "notice", ObjectKey = "notice",
                Logic = new GrimoireObjectLogic { version = 7, functions = new[] { show } } };
            var use = new GrimoireObjectLogic.Function { name = "OnUse", steps = new[] {
                new GrimoireObjectLogic.Step { calls = new[] {
                    new GrimoireDialogFunctionCall { objectId = "notice", functionName = "Show" } } } } };
            var cookie = new GrimoireObjectSnapshot { ObjectId = "cookie", ObjectKey = "cookie",
                Logic = new GrimoireObjectLogic { version = 7, functions = new[] { use } } };
            var completed = new List<string>();
            void OnComplete(GrimoireObjectSnapshot obj, string name) => completed.Add(obj.ObjectId + "." + name);
            GrimoireObjectCache.Register(target);
            GrimoireObjectCache.Register(cookie);
            GrimoireObjectLogic.FunctionCompleted += OnComplete;
            try
            {
                var call = new GrimoireObjectLogic.Invocation(null, cookie, cookie, use);
                Assert.AreEqual(GrimoireObjectLogic.Progress.Completed, call.Next(out _, out _));
                CollectionAssert.AreEqual(new[] { "notice.Show", "cookie.OnUse" }, completed);
                completed.Clear();
                show.steps = new[] { new GrimoireObjectLogic.Step { calls = new[] {
                    new GrimoireDialogFunctionCall { objectId = "cookie", functionName = "OnUse" } } } };
                call = new GrimoireObjectLogic.Invocation(null, cookie, cookie, use);
                LogAssert.Expect(LogType.Warning, "[Grimoire Logic] notice.Show: Recursive call to 'cookie.OnUse'.");
                Assert.AreEqual(GrimoireObjectLogic.Progress.Failed, call.Next(out _, out _));
                Assert.IsEmpty(completed);
            }
            finally
            {
                GrimoireObjectLogic.FunctionCompleted -= OnComplete;
                GrimoireObjectCache.Clear();
            }
        }

        [Test]
        public void PlayerStartsAtRequestedNodeAndKeepsCurrentDialogOnInvalidNode()
        {
            _asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            _asset.SetImportedData("dialog-id", "intro", "Intro", "", "game-id", "", "none", "first",
                new List<GrimoireDialogVariable>(), new List<GrimoireDialogNode>
                {
                    new GrimoireDialogNode { identifier = "first", text = "First" },
                    new GrimoireDialogNode { identifier = "second", text = "Second" },
                });
            _gameObject = new GameObject("Dialog test player");
            var player = _gameObject.AddComponent<GrimoireDialogPlayer>();

            player.StartDialog(_asset, "second");
            Assert.AreEqual("second", player.CurrentLine.NodeId);

            LogAssert.Expect(LogType.Warning, "[Grimoire Dialog] Node 'missing' was not found in 'Intro'.");
            player.StartDialog(_asset, "missing");
            Assert.AreEqual("second", player.CurrentLine.NodeId);

            player.StartDialog(_asset);
            Assert.AreEqual("first", player.CurrentLine.NodeId);
        }

        [Test]
        public void PrivateFunctionWritesThenPlaysDialogsFromTheLiveFieldOwner()
        {
            var receiver = new GrimoireObjectSnapshot { ObjectId = "scene" };
            var owner = new GrimoireObjectSnapshot { ObjectId = "npc" };
            var field = new GrimoireCachedField { FieldId = "dialogue", FieldType = "dialog", Value = "before" };
            owner.Fields.Add(field);
            // The receiver also has a dialogue field. These actions read the NPC's field.
            receiver.Fields.Add(new GrimoireCachedField { FieldId = "dialogue", FieldType = "dialog", Value = "wrong" });
            receiver.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
                ""version"":6, ""functions"":[{""name"":""OnTriggerEnter"", ""steps"":[
                    {""depth"":0},
                    {""depth"":1, ""sets"":[{""left"":{""kind"":""objectField"",""objectId"":""npc"",""value"":""dialogue""},
                        ""op"":""equal"",""right"":{""kind"":""string"",""value"":""after""}}]},
                    {""depth"":2, ""dialogs"":[{""id"":""after""},{""field"":""dialogue"",""objectId"":""npc"",""start"":""hello""}]}
                ]}]}");
            var fn = receiver.Logic.functions[0];
            var dependencies = new GrimoireLogicDependencies();
            dependencies.Include(receiver, fn);
            dependencies.IncludeFieldDialogs(owner, fn, receiver.ObjectId);
            CollectionAssert.AreEquivalent(new[] { "before", "after" }, dependencies.DialogIds);
            CollectionAssert.AreEqual(new[] { "npc" }, receiver.LogicObjectIds());
            _asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            _asset.SetImportedData("after", "after", "After", "", "game", "", "none", "hello",
                new List<GrimoireDialogVariable>(), new List<GrimoireDialogNode> { new GrimoireDialogNode { identifier = "hello" } });
            receiver.LogicDialogs.Add(_asset);
            GrimoireObjectCache.Register(owner);
            try
            {
                var call = new GrimoireObjectLogic.Invocation(null, receiver, receiver, fn);
                Assert.AreEqual(GrimoireObjectLogic.Progress.Dialog, call.Next(out var dialog, out _));
                Assert.AreSame(_asset, dialog);
                Assert.AreEqual("after", field.Value);
                Assert.AreEqual(GrimoireObjectLogic.Progress.Dialog, call.Next(out dialog, out var start));
                Assert.AreSame(_asset, dialog);
                Assert.AreEqual("hello", start);
                Assert.AreEqual(GrimoireObjectLogic.Progress.Completed, call.Next(out _, out _));
            }
            finally { GrimoireObjectCache.Clear(); }
        }

        [UnityTest]
        public System.Collections.IEnumerator ConnectedFunctionRunsSharedEffectsOnlyAfterItsDialogCompletes()
        {
            yield return new EnterPlayMode();
            _asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            _asset.SetImportedData("intro", "intro", "Intro", "", "game", "", "none", "hello",
                new List<GrimoireDialogVariable>(), new List<GrimoireDialogNode>
                {
                    new GrimoireDialogNode { identifier = "hello", text = "Hello" }
                });
            _gameObject = new GameObject("Scene dialog player");
            var player = _gameObject.AddComponent<GrimoireDialogPlayer>();

            var link = _gameObject.AddComponent<GrimoireObjectLink>();
            link.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
            var snapshot = new GrimoireObjectSnapshot { ObjectId = "npc", ObjectKey = "shopkeeper" };
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "greeting", FieldType = "dialog", Value = "intro" });
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "spoken", Kind = "boolean", Value = "false" });
            snapshot.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
                ""version"":1, ""functions"":[{""name"":""OnInteract"",""steps"":[
                  {""depth"":0, ""conditions"":[{""terms"":[{
                    ""left"":{""kind"":""field"",""value"":""spoken""}, ""op"":""equal"",
                    ""right"":{""kind"":""boolean"",""value"":""false""}}]}],
                    ""dialogs"":[{""field"":""greeting"", ""start"":""hello""}]},
                  {""depth"":1, ""sets"":[{""left"":{""kind"":""field"",""value"":""spoken""},
                    ""op"":""equal"",""right"":{""kind"":""boolean"",""value"":""true""}}]}]}]}");
            var binding = GrimoireLogicDependencies.LoadAsync("game", snapshot, null, null,
                new Dictionary<string, GrimoireDialogAsset> { ["intro"] = _asset });
            while (!binding.IsCompleted) yield return null;
            Assert.IsTrue(binding.Result.Success, binding.Result.Error);
            link.ReplaceSnapshot(snapshot);
            Assert.IsTrue(link.TriggerFunction("OnInteract"));
            Assert.AreSame(_asset, player.CurrentDialog);
            Assert.IsTrue(link.TryGetBool("spoken", out var before));
            Assert.IsFalse(before);

            player.Stop();
            Assert.IsTrue(link.TryGetBool("spoken", out var stopped));
            Assert.IsFalse(stopped);
            Assert.IsTrue(link.TriggerFunction("OnInteract"));
            player.Next();
            Assert.IsFalse(player.IsPlaying);
            Assert.IsTrue(link.TryGetBool("spoken", out var after));
            Assert.IsTrue(after);
            link.OnInteract();
            Assert.IsFalse(player.IsPlaying, "The guard must skip the dialog and its linked steps.");
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public System.Collections.IEnumerator DoorWaitsForFinalLineBeforeOpeningLoadingAndNotifyingHandlers()
        {
            yield return new EnterPlayMode();
            CheckDoorSequence();
            yield return new ExitPlayMode();
        }

        private void CheckDoorSequence()
        {
            _asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            _asset.SetImportedData("door", "door", "Door", "", "game", "", "none", "first",
                new List<GrimoireDialogVariable>(), new List<GrimoireDialogNode>
                {
                    new GrimoireDialogNode { identifier = "first", text = "Ready?",
                        next = new GrimoireDialogLink { nextNode = "last" } },
                    new GrimoireDialogNode { identifier = "last", type = GrimoireDialogNodeType.End, text = "Let's go!" }
                });
            _gameObject = new GameObject("Door");
            var player = _gameObject.AddComponent<GrimoireDialogPlayer>();
            var door = _gameObject.AddComponent<GrimoireObjectLink>();
            door.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
            var snapshot = new GrimoireObjectSnapshot { ObjectId = "door" };
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "dialog", FieldType = "dialog", Value = "door" });
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "open", Kind = "boolean", Value = "false" });
            snapshot.LogicDialogs.Add(_asset);
            snapshot.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
                ""version"":4, ""functions"":[{""name"":""OnInteract"",""steps"":[
                  {""depth"":0,""dialogs"":[{""field"":""dialog""}]},
                  {""depth"":1,""sets"":[{""left"":{""kind"":""field"",""value"":""open""},
                    ""op"":""equal"",""right"":{""kind"":""boolean"",""value"":""true""}}]},
                  {""depth"":1,""conditions"":[{""terms"":[{
                    ""left"":{""kind"":""field"",""value"":""open""},""op"":""equal"",
                    ""right"":{""kind"":""boolean"",""value"":""true""}}]}],
                   ""sets"":[{""left"":{""kind"":""objectField"",""objectId"":""manager"",""value"":""activeScene""},
                    ""op"":""equal"",""right"":{""kind"":""string"",""value"":""Forest""}}]}]}]}");
            door.ReplaceSnapshot(snapshot);
            var manager = new GameObject("Manager").AddComponent<GrimoireObjectLink>();
            manager.transform.SetParent(_gameObject.transform);
            manager.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
            var game = new GrimoireObjectSnapshot { ObjectId = "manager" };
            game.Fields.Add(new GrimoireCachedField { FieldId = "activeScene", Kind = "text", Value = "House" });
            manager.ReplaceSnapshot(game);

            var events = new List<string>();
            void Changed(GrimoireObjectLink link, GrimoireRuntimeFieldChange change)
            {
                if (link == door || link == manager) events.Add(change.FieldId);
            }
            void Triggered(GrimoireObjectLink link, string name)
            {
                if (link == door) events.Add(name);
            }
            GrimoireObjectLink.RuntimeFieldChanged += Changed;
            GrimoireObjectLink.FunctionTriggered += Triggered;
            try
            {
                door.OnInteract();
                Assert.AreEqual("first", player.CurrentLine.NodeId);
                CollectionAssert.IsEmpty(events);
                Assert.IsFalse(door.TriggerFunction("OnInteract"), "A busy player must reject a duplicate interaction.");
                player.Stop();
                CollectionAssert.IsEmpty(events, "Cancelling must discard the remaining steps and handlers.");

                player.OnDialogEnded.AddListener(() => events.Add("closed"));
                Assert.IsTrue(door.TriggerFunctionOnCompletion("OnInteract", () => events.Add("completed")));
                player.Next();
                Assert.AreEqual("last", player.CurrentLine.NodeId);
                CollectionAssert.IsEmpty(events);
                player.Next();
                Assert.IsFalse(player.IsPlaying);
                CollectionAssert.AreEqual(new[] { "closed", "open", "activeScene", "completed", "OnInteract" }, events);
                Assert.IsTrue(manager.TryGetString("activeScene", out var scene));
                Assert.AreEqual("Forest", scene);
            }
            finally
            {
                GrimoireObjectLink.RuntimeFieldChanged -= Changed;
                GrimoireObjectLink.FunctionTriggered -= Triggered;
            }
        }

        [UnityTest]
        public System.Collections.IEnumerator RegisteringAnotherLinkPreservesLiveLogicTargets()
        {
            yield return new EnterPlayMode();
            _gameObject = new GameObject("Door");
            var link = _gameObject.AddComponent<GrimoireObjectLink>();
            var objective = new GrimoireObjectSnapshot { ObjectId = "objective", ObjectKey = "quests/leave" };
            objective.Fields.Add(new GrimoireCachedField { FieldId = "complete", Kind = "boolean", Value = "false" });
            link.RememberNestedSnapshot(objective);
            var other = new GameObject("Another door").AddComponent<GrimoireObjectLink>();
            other.transform.SetParent(_gameObject.transform);
            other.RememberNestedSnapshot(JsonUtility.FromJson<GrimoireObjectSnapshot>(JsonUtility.ToJson(objective)));
            objective.SetFieldValue("complete", "true");
            GrimoireObjectCache.Register(other);
            Assert.IsTrue(GrimoireObjectCache.TryGet("quests/leave", out var cached));
            Assert.AreSame(objective, cached);
            Assert.IsTrue(cached.TryGetBool("complete", out var done) && done);
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public System.Collections.IEnumerator BedCountsCompletedInteractionsWhenItsConditionPasses()
        {
            yield return new EnterPlayMode();
            _asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            _asset.SetImportedData("rest", "rest", "Rest", "", "game", "", "none", "hello",
                new List<GrimoireDialogVariable>(), new List<GrimoireDialogNode>
                {
                    new GrimoireDialogNode { identifier = "hello", text = "Rest here?" }
                });
            _gameObject = new GameObject("Bed");
            var player = _gameObject.AddComponent<GrimoireDialogPlayer>();
            var link = _gameObject.AddComponent<GrimoireObjectLink>();
            link.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
            var snapshot = new GrimoireObjectSnapshot { ObjectId = "bed" };
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "dialogue", FieldType = "dialog", Value = "rest" });
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "interacted", Kind = "boolean", Value = "false" });
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "count", Kind = "number", Value = "3" });
            snapshot.LogicDialogs.Add(_asset);
            snapshot.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
                ""version"":1, ""functions"":[{""name"":""OnInteract"",""steps"":[
                  {""depth"":0,""dialogs"":[{""field"":""dialogue""}]},
                  {""depth"":1,""conditions"":[{""terms"":[{
                    ""left"":{""kind"":""field"",""value"":""interacted""},""op"":""equal"",
                    ""right"":{""kind"":""boolean"",""value"":""true""}}]}],
                   ""sets"":[{""left"":{""kind"":""field"",""value"":""count""},""op"":""add"",
                    ""right"":{""kind"":""number"",""value"":""1""}}]}]}]}");
            link.ReplaceSnapshot(snapshot);

            link.OnInteract();
            Assert.AreSame(_asset, player.CurrentDialog);
            player.Next();
            Assert.IsTrue(link.TryGetNumber("count", out var count));
            Assert.AreEqual(3, count, "A false condition skips the increment.");

            link.OnInteract();
            link.SetFieldValue("interacted", true);
            Assert.IsTrue(link.TryGetNumber("count", out count));
            Assert.AreEqual(3, count, "The count stays unchanged during playback.");
            player.Next();
            Assert.IsTrue(link.TryGetNumber("count", out count));
            Assert.AreEqual(4, count, "Read the condition after the dialog completes.");

            link.OnInteract();
            player.Stop();
            Assert.IsTrue(link.TryGetNumber("count", out count));
            Assert.AreEqual(4, count, "Cancelling skips the increment.");
            link.OnInteract();
            player.Next();
            Assert.IsTrue(link.TryGetNumber("count", out count));
            Assert.AreEqual(5, count, "Each completed interaction adds to the current count.");
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public System.Collections.IEnumerator UnityEventInvokesTheNamedConnectedFunction()
        {
            yield return new EnterPlayMode();
            _gameObject = new GameObject("Merchant");
            var link = _gameObject.AddComponent<GrimoireObjectLink>();
            link.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
            var snapshot = new GrimoireObjectSnapshot { ObjectId = "merchant" };
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "state", Kind = "text", Value = "idle" });
            snapshot.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
                ""version"":1, ""functions"":[
                {""name"":""Inspect"",""steps"":[{""sets"":[{
                    ""left"":{""kind"":""field"",""value"":""state""},""op"":""equal"",
                    ""right"":{""kind"":""string"",""value"":""inspected""}}]}]},
                {""name"":""Offer trade — Élodie"",""steps"":[{""sets"":[{
                    ""left"":{""kind"":""field"",""value"":""state""},""op"":""equal"",
                    ""right"":{""kind"":""string"",""value"":""trading""}}]}]}]}");
            link.ReplaceSnapshot(snapshot);

            var trade = new UnityEngine.Events.UnityEvent();
            UnityEditor.Events.UnityEventTools.AddStringPersistentListener(trade, link.InvokeFunction, "Offer trade — Élodie");
            trade.Invoke();
            Assert.IsTrue(link.TryGetString("state", out var afterTrade));
            Assert.AreEqual("trading", afterTrade);
            Assert.IsTrue(link.TriggerFunction("Inspect"));
            Assert.IsTrue(link.TryGetString("state", out var afterInspect));
            Assert.AreEqual("inspected", afterInspect);
            yield return new ExitPlayMode();
        }

        [Test]
        public void CopiedStartCodeEscapesNodeIdentifier()
        {
            Assert.AreEqual(
                "GrimoireDialogPlayer.Main.StartDialog(dialogAsset, \"part\\\"two\\\\end\");",
                GrimoireDialogStartCode.ForNode("part\"two\\end"));
        }

        [UnityTest]
        public System.Collections.IEnumerator SharedGiveItemTransfersTheCurrentInventoryAfterDialogCompletion()
        {
            yield return new EnterPlayMode();
            _asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            _asset.SetImportedData("pickup", "pickup", "Pickup", "", "game", "", "none", "first",
                new List<GrimoireDialogVariable>(), new List<GrimoireDialogNode>
                {
                    new GrimoireDialogNode { identifier = "first", text = "A basket of food." }
                });
            _gameObject = new GameObject("Table");
            var player = _gameObject.AddComponent<GrimoireDialogPlayer>();
            var table = _gameObject.AddComponent<GrimoireObjectLink>();
            table.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
            var snapshot = new GrimoireObjectSnapshot { ObjectId = "table" };
            var inventory = new GrimoireCachedField
                { FieldId = "inventory", FieldType = "glossaryItem", Multiple = true };
            inventory.References.Add(new GrimoireObjectRef { Id = "basket" });
            snapshot.Fields.Add(inventory);
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "dialogue", FieldType = "dialog", Value = "pickup" });
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "givesItem", Kind = "boolean", Value = "true" });
            snapshot.LogicDialogs.Add(_asset);
            snapshot.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
              ""version"":4,""functions"":[{""name"":""OnInteract"",""steps"":[
                {""depth"":0,""dialogs"":[{""field"":""dialogue""}]},
                {""depth"":1,""conditions"":[{""terms"":[{
                  ""left"":{""kind"":""field"",""value"":""givesItem""},""op"":""equal"",
                  ""right"":{""kind"":""boolean"",""value"":""true""}}]}],
                 ""sets"":[
                  {""left"":{""kind"":""objectField"",""objectId"":""red"",""value"":""items""},
                   ""op"":""append"",""right"":{""kind"":""field"",""value"":""inventory""}},
                  {""left"":{""kind"":""field"",""value"":""inventory""},
                   ""op"":""subtract"",""right"":{""kind"":""field"",""value"":""inventory""}}]}]}]}");
            table.ReplaceSnapshot(snapshot);
            var redObject = new GameObject("Red");
            redObject.transform.SetParent(_gameObject.transform);
            var red = redObject.AddComponent<GrimoireObjectLink>();
            red.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
            var redSnapshot = new GrimoireObjectSnapshot { ObjectId = "red" };
            var items = new GrimoireCachedField { FieldId = "items", FieldType = "objectList", Multiple = true };
            redSnapshot.Fields.Add(items);
            red.ReplaceSnapshot(redSnapshot);
            GrimoireObjectCache.Register(new GrimoireObjectSnapshot { ObjectId = "basket", ObjectKey = "items/basket" });

            Assert.IsTrue(table.TriggerFunction("OnInteract"));
            Assert.AreSame(_asset, player.CurrentDialog);
            player.Stop();
            CollectionAssert.AreEqual(new[] { "basket" }, inventory.ReferencedIds());
            Assert.IsEmpty(items.ReferencedIds());

            table.OnInteract();
            player.Next();
            CollectionAssert.AreEqual(new[] { "basket" }, items.ReferencedIds());
            Assert.IsEmpty(inventory.ReferencedIds());

            table.OnInteract();
            table.SetFieldValue("inventory", "apple,items/basket,apple,map");
            player.Next();
            CollectionAssert.AreEqual(new[] { "basket", "apple", "map" }, items.ReferencedIds());
            Assert.IsEmpty(inventory.ReferencedIds());
            Assert.IsEmpty(inventory.Values);
            Assert.IsEmpty(inventory.References);

            table.ClearRuntimeChanges();
            red.ClearRuntimeChanges();
            table.OnInteract();
            player.Next();
            Assert.IsFalse(table.HasRuntimeChanges);
            Assert.IsFalse(red.HasRuntimeChanges);
            yield return new ExitPlayMode();
        }

        [Test]
        public void SubtractListRemovesOnlyMatchingItemsAndValidatesSourcesBeforeWriting()
        {
            _gameObject = new GameObject("Inventory");
            var link = _gameObject.AddComponent<GrimoireObjectLink>();
            link.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
            var data = new GrimoireObjectSnapshot { ObjectId = "inventory-owner" };
            var items = new GrimoireCachedField { FieldId = "items", FieldType = "glossaryItem",
                Multiple = true, Value = "key,apple,map,apple,coin" };
            data.Fields.Add(items);
            data.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
              ""version"":4,""functions"":[{""name"":""Remove"",""steps"":[{""sets"":[
                {""left"":{""kind"":""field"",""value"":""items""},""op"":""append"",
                 ""right"":{""kind"":""string"",""value"":""ticket""}},
                {""left"":{""kind"":""field"",""value"":""items""},""op"":""subtract"",
                 ""right"":{""kind"":""objectField"",""objectId"":""other"",""value"":""remove""}}]}]}]}");
            link.ReplaceSnapshot(data);
            var other = new GrimoireObjectSnapshot { ObjectId = "other" };
            var remove = new GrimoireCachedField { FieldId = "remove", FieldType = "text",
                Multiple = true, Value = "apple,coin,missing" };
            other.Fields.Add(remove);
            GrimoireObjectCache.Register(other);
            try
            {
                LogAssert.Expect(LogType.Warning, "[Grimoire Logic] .Remove: 'remove' must contain object references.");
                Assert.IsFalse(link.TriggerFunction("Remove"));
                Assert.IsFalse(link.HasRuntimeChanges);
                remove.FieldType = "objectList";
                Assert.IsTrue(link.TriggerFunction("Remove"));
                CollectionAssert.AreEqual(new[] { "key", "map", "ticket" }, items.ReferencedIds());
                CollectionAssert.AreEqual(new[] { "apple", "coin", "missing" }, remove.ReferencedIds());
            }
            finally { GrimoireObjectCache.Clear(); }
        }

        [Test]
        public void ConnectedFunctionUpdatesAnotherObjectAndRemovesOnlyTheChosenReference()
        {
            _gameObject = new GameObject("Item");
            var item = _gameObject.AddComponent<GrimoireObjectLink>();
            item.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
            var itemData = new GrimoireObjectSnapshot { ObjectId = "tonic-id", ObjectKey = "items/tonic" };
            itemData.Logic = JsonUtility.FromJson<GrimoireObjectLogic>(@"{
              ""version"":2,""functions"":[{""name"":""Apply"",""steps"":[{
                ""conditions"":[{""terms"":[{""left"":{""kind"":""objectField"",""objectId"":""actor-id"",""value"":""pace""},
                  ""op"":""less_than"",""right"":{""kind"":""number"",""value"":""7""}}]}],
                ""sets"":[{""left"":{""kind"":""objectField"",""objectId"":""actor-id"",""value"":""pace""},
                  ""op"":""equal"",""right"":{""kind"":""number"",""value"":""7""}},
                {""left"":{""kind"":""objectField"",""objectId"":""actor-id"",""value"":""pouch""},
                  ""op"":""subtract"",""right"":{""kind"":""string"",""value"":""tonic-id""}}]}]}]}");
            item.ReplaceSnapshot(itemData);
            var actor = new GrimoireObjectSnapshot { ObjectId = "actor-id" };
            actor.Fields.Add(new GrimoireCachedField { FieldId = "pace", Kind = "number", Value = "2" });
            GrimoireObjectCache.Register(actor);
            try
            {
                LogAssert.Expect(LogType.Warning, "[Grimoire Logic] .Apply: Missing field 'pouch' on 'actor-id'.");
                item.TriggerFunction("Apply");
                Assert.AreEqual("2", actor.Fields[0].Value);
                var pouch = new GrimoireCachedField { FieldId = "pouch", FieldType = "glossaryItem",
                    Multiple = true, Value = "key,items/tonic,map" };
                actor.Fields.Add(pouch);
                Assert.IsTrue(item.TriggerFunction("Apply"));
                Assert.AreEqual("7", actor.Fields[0].Value);
                CollectionAssert.AreEqual(new[] { "key", "map" }, pouch.ReferencedIds());
                pouch.Value = "tonic-id";
                pouch.References.Clear();
                pouch.Values.Clear();
                Assert.IsTrue(item.TriggerFunction("Apply"));
                CollectionAssert.AreEqual(new[] { "tonic-id" }, pouch.ReferencedIds());
            }
            finally { GrimoireObjectCache.Clear(); }
        }
    }
}
