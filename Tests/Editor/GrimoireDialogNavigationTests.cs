using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace Grimoire.PluginV2.Tests
{
    public class GrimoireDialogNavigationTests
    {
        [UnityTest]
        public IEnumerator NavigateSubmitRefreshAndRestoreSelection()
        {
            yield return new EnterPlayMode();
            var root = new GameObject("Dialog");
            root.SetActive(false);
            var eventObject = new GameObject("Events", typeof(EventSystem));
            var events = eventObject.GetComponent<EventSystem>();
            var outside = new GameObject("Menu button", typeof(RectTransform), typeof(Button));
            events.SetSelectedGameObject(outside);
            var asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
            try
            {
                var player = root.AddComponent<GrimoireDialogPlayer>();
                var view = root.AddComponent<GrimoireDialogView>();
                view.player = player;
                view.continueButton = MakeButton("Continue", root);
                view.choiceButtonTemplate = MakeButton("Choice template", root);
                root.SetActive(true);

                asset.SetImportedData("id", "key", "Test", "", "", "", "none", "first", null,
                    new List<GrimoireDialogNode>
                    {
                        new GrimoireDialogNode { identifier = "first", text = "First", next = Link("ask") },
                        new GrimoireDialogNode { identifier = "ask", type = GrimoireDialogNodeType.Question,
                            options = new List<GrimoireDialogOption>
                            {
                                new GrimoireDialogOption { id = "a", text = "Again", link = Link("first") },
                                new GrimoireDialogOption { id = "b", text = "Finish", link = Link("last") },
                            } },
                        new GrimoireDialogNode { identifier = "last", text = "Done" },
                    });
                player.StartDialog(asset);
                Assert.AreSame(view.continueButton.gameObject, events.currentSelectedGameObject);
                yield return null;
                Submit(events);
                var first = events.currentSelectedGameObject;
                Assert.AreEqual("Choice 1", first.name);
                Move(events, MoveDirection.Down);
                Assert.AreEqual("Choice 2", events.currentSelectedGameObject.name);
                Move(events, MoveDirection.Right);
                Assert.AreSame(first, events.currentSelectedGameObject);
                Move(events, MoveDirection.Up);
                player.Refresh();
                Assert.AreEqual("Choice 2", events.currentSelectedGameObject.name);
                yield return null;
                Submit(events);
                Assert.AreEqual("last", player.CurrentLine.NodeId);
                Assert.AreSame(view.continueButton.gameObject, events.currentSelectedGameObject);
                yield return null;
                Submit(events);
                Assert.IsFalse(player.IsPlaying);
                Assert.AreSame(outside, events.currentSelectedGameObject);
            }
            finally
            {
                Object.Destroy(root);
                Object.Destroy(outside);
                Object.Destroy(eventObject);
                Object.Destroy(asset);
            }
            yield return new ExitPlayMode();
        }

        private static Button MakeButton(string name, GameObject parent)
        {
            var button = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button));
            button.transform.SetParent(parent.transform);
            return button.GetComponent<Button>();
        }

        private static GrimoireDialogLink Link(string id) => new GrimoireDialogLink { nextNode = id };

        private static void Submit(EventSystem events) =>
            ExecuteEvents.Execute(events.currentSelectedGameObject, new BaseEventData(events), ExecuteEvents.submitHandler);

        private static void Move(EventSystem events, MoveDirection direction) =>
            ExecuteEvents.Execute(events.currentSelectedGameObject,
                new AxisEventData(events) { moveDir = direction }, ExecuteEvents.moveHandler);
    }
}
