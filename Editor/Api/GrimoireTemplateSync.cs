using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;

namespace Grimoire.PluginV2.Editor
{
    internal sealed class TemplateSchema
    {
        public string id, game_id, name, parent_id;
        public TemplateSection[] sections;
    }

    internal sealed class TemplateSection
    {
        public string id;
        public TemplateField[] fields;
    }

    internal sealed class TemplateField
    {
        public string id, label, type, documentation;
        public bool multiple;
    }

    internal static class GrimoireTemplateSync
    {
        private const string Folder = "Assets/GrimoireGenerated/Templates";
        private const string Assembly = "Grimoire.Generated.Templates";
        private static readonly Dictionary<string, Task<string>> Pending = new Dictionary<string, Task<string>>();

        // A failed or interrupted schema fetch must leave working game code intact.
        internal static async Task RefreshAsync(string gameId, string context, Action<string> warning)
        {
            if (!GrimoireContentSync.CanApply(context) || gameId != GrimoireSettings.GameId) return;
            if (!Pending.TryGetValue(context, out var task))
                Pending[context] = task = DownloadAndWriteAsync(gameId, context);
            try
            {
                var error = await task;
                if (error != null) warning("Template IntelliSense: " + error);
            }
            finally
            {
                if (Pending.TryGetValue(context, out var current) && current == task) Pending.Remove(context);
            }
        }

        private static async Task<string> DownloadAndWriteAsync(string gameId, string context)
        {
            try
            {
                var templates = new List<TemplateSchema>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                const int limit = 200;
                for (var offset = 0; ; offset += limit)
                {
                    var page = await GrimoireApiClient.ListTemplatesAsync(gameId, limit, offset);
                    if (!GrimoireContentSync.CanApply(context)) return null;
                    if (!page.Success) return page.Error ?? "Could not read the template directory.";
                    if (page.Data == null) return "The template directory was missing from the response.";
                    foreach (var template in page.Data)
                    {
                        if (template?.game_id != gameId || string.IsNullOrEmpty(template.id) || !seen.Add(template.id))
                            return "The template directory contained unexpected or repeated entries. Sync again.";
                        templates.Add(template);
                    }
                    if (page.Data.Length < limit) break;
                }

                WriteBindings(gameId, templates);
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        internal static void WriteBindings(string gameId, IReadOnlyList<TemplateSchema> templates)
        {
            var game = Guid.Parse(gameId).ToString("N");
            var path = $"{Folder}/Game_{game}.g.cs";
            if (templates.Count == 0 && !File.Exists(path)) return;
            var source = GrimoireTemplateGenerator.Generate(game, templates);
            Directory.CreateDirectory(Folder);
            var definition = $"{Folder}/{Assembly}.asmdef";
            const string asmdef = "{\n    \"name\": \"Grimoire.Generated.Templates\",\n    \"references\": [\"Grimoire.PluginV2.Runtime\"]\n}\n";
            if (WriteIfChanged(definition, asmdef)) AssetDatabase.ImportAsset(definition);
            if (WriteIfChanged(path, source)) AssetDatabase.ImportAsset(path);
        }

        internal static bool WriteIfChanged(string path, string content)
        {
            if (File.Exists(path) && File.ReadAllText(path) == content) return false;
            var temporary = path + ".tmp";
            try
            {
                File.WriteAllText(temporary, content);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            return true;
        }
    }
}
