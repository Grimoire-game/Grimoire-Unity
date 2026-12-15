using System;
using System.IO;
using Grimoire.PluginV2.Editor;
using NUnit.Framework;
using UnityEngine;

namespace Grimoire.PluginV2.Tests
{
    public class GrimoireTemplateTests
    {
        private const string Game = "14d7072a-0f47-4cd7-8fd1-1b7abcf0e908";

        private static TemplateSchema Schema(string id, string label, params TemplateField[] fields) =>
            new TemplateSchema { id = id, game_id = Game, name = label, sections = new[] { new TemplateSection { id = id, fields = fields } } };

        [Test]
        public void InheritedFieldsUseStableIdsAndCollidingLabelsProduceDistinctMembers()
        {
            var a = Schema("a", "Character",
                new TemplateField { id = "speed\"id", label = "Move speed", type = "float", documentation = "In <m/s>\nper tick" });
            var b = Schema("b", "1 hero",
                new TemplateField { id = "z", label = "Move-speed", type = "boolean" },
                new TemplateField { id = "bag", label = "Bag", type = "objectList" });
            b.parent_id = a.id;
            var text = GrimoireTemplateGenerator.Generate(Game, new[] { b, a });
            StringAssert.Contains("TryAs_1Hero", text);
            StringAssert.Contains("double MoveSpeed => _link.TryGetNumber(\"speed\\\"id\"", text);
            StringAssert.Contains("bool MoveSpeed_2", text);
            StringAssert.Contains("In &lt;m/s&gt; per tick", text);
            StringAssert.Contains("IReadOnlyList<global::Grimoire.PluginV2.GrimoireObjectRef> Bag", text);
            Assert.AreEqual(text, GrimoireTemplateGenerator.Generate(Game, new[] { a, b }));
            b.parent_id = "missing";
            Assert.Throws<InvalidDataException>(() => GrimoireTemplateGenerator.Generate(Game, new[] { b, a }));
        }

        [Test]
        public void ChangingValuesDoesNotRewriteSourceAndSchemaChangesReplaceIt()
        {
            var path = Path.GetTempFileName();
            try
            {
                var field = new TemplateField { id = "f", label = "Score", type = "number" };
                var schemas = new[] { Schema("a", "Player", field) };
                var first = GrimoireTemplateGenerator.Generate(Game, schemas);
                Assert.IsTrue(GrimoireTemplateSync.WriteIfChanged(path, first));
                Assert.IsFalse(GrimoireTemplateSync.WriteIfChanged(path, first));
                field.label = "Health";
                Assert.IsTrue(GrimoireTemplateSync.WriteIfChanged(path, GrimoireTemplateGenerator.Generate(Game, schemas)));
                StringAssert.DoesNotContain(" Score ", File.ReadAllText(path));
            }
            finally { File.Delete(path); }
        }

        [Test]
        public void ApiIdentitySurvivesSerializationAndRepeatedReadsSeeRuntimeValues()
        {
            var source = new ObjectViewDocument { @object = new ObjectSummary { game_id = Game, template = new ObjectTemplateRef { id = "t" } } };
            var snapshot = GrimoireObjectSnapshotMapper.FromDocument(source);
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "other", Label = "scores" });
            snapshot.Fields.Add(new GrimoireCachedField { FieldId = "scores", Multiple = true, Kind = "number", Values = { "3", "7" } });
            var go = new GameObject();
            try
            {
                var link = go.AddComponent<GrimoireObjectLink>();
                link.DataSource = GrimoireObjectLinkSource.ConnectedSnapshot;
                link.ReplaceSnapshot(JsonUtility.FromJson<GrimoireObjectSnapshot>(JsonUtility.ToJson(snapshot)));
                Assert.AreEqual(Game, link.ApiSnapshot.GameId);
                Assert.AreEqual("t", link.ApiSnapshot.TemplateId);
                CollectionAssert.AreEqual(new double[] { 3, 7 }, GrimoireTemplateLists.NumberValues(link, "scores"));
                link.ApiSnapshot.SetFieldValue("scores", "5");
                CollectionAssert.AreEqual(new double[] { 5, 7 }, GrimoireTemplateLists.NumberValues(link, "scores"));
                Assert.IsTrue(link.SetFieldValue("scores", "4, 9"));
                CollectionAssert.AreEqual(new double[] { 4, 9 }, GrimoireTemplateLists.NumberValues(link, "scores"));
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }
}
