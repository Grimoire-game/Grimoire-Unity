using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Grimoire.PluginV2.Editor
{
    /// <summary>A snapshot of the update rows included in a Content Library pull.</summary>
    internal sealed class GrimoireSyncChanges
    {
        internal enum Revision { Untracked, Missing, Unknown, Changed, Current }

        internal readonly List<VariableResource> Variables = new List<VariableResource>();
        internal readonly List<DialogSummary> Dialogs = new List<DialogSummary>();
        internal readonly List<ObjectSummary> Objects = new List<ObjectSummary>();
        internal int Count => Variables.Count + Dialogs.Count + Objects.Count;

        internal static Revision CompareRevision(bool present, string local, string remote)
        {
            if (!present) return Revision.Missing;
            if (!DateTimeOffset.TryParse(local, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var saved) ||
                !DateTimeOffset.TryParse(remote, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var listed))
                return Revision.Unknown;
            return saved == listed ? Revision.Current : Revision.Changed;
        }

        internal static Revision ObjectRevision(ObjectSummary item, IEnumerable<GrimoireObjectLink> links)
        {
            var status = Revision.Untracked;
            foreach (var link in links)
            {
                var revision = LinkRevision(item, link);
                if (revision == Revision.Missing || revision == Revision.Changed) return revision;
                if (status != Revision.Unknown) status = revision;
            }
            return status;
        }

        private static Revision LinkRevision(ObjectSummary item, GrimoireObjectLink link)
        {
            var snapshot = link.ApiSnapshot;
            var matches = string.Equals(snapshot?.ObjectId, item.id, StringComparison.OrdinalIgnoreCase);
            return CompareRevision(matches, snapshot?.SyncedSourceRevision, item.updated_at);
        }

        internal async Task<ApiResult<GrimoireSyncEverything.Summary>> RunAsync(string gameId,
            Func<string, float, bool> progress)
        {
            var summary = new GrimoireSyncEverything.Summary();
            var result = ApiResult<GrimoireSyncEverything.Summary>.Ok(summary);
            var context = GrimoireContentSync.CurrentContext();
            var processed = 0;
            bool Stop(string message)
            {
                summary.Cancelled = progress(message, (float)processed / Count);
                return summary.Cancelled;
            }

            if (Count == 0) return result;
            if (!await GrimoireAuthSession.EnsureFreshTokenAsync())
                return ApiResult<GrimoireSyncEverything.Summary>.Fail("Your Grimoire session has expired. Sign in again.");

            GrimoireTranslationCatalog catalog = null;
            if (Dialogs.Count > 0 || Variables.Any(v => v.elements?.Any(e => !string.IsNullOrEmpty(e?.string_id)) == true))
            {
                if (Stop("Loading translations for changed content…")) return result;
                var translations = await GrimoireTranslationCatalog.LoadAsync(gameId);
                if (!translations.Success)
                    return ApiResult<GrimoireSyncEverything.Summary>.Fail(translations.Error, translations.Code, translations.HttpStatus);
                catalog = translations.Data;
            }

            foreach (var variable in Variables)
            {
                if (Stop($"Syncing variable '{variable.name}'…")) return result;
                var synced = await GrimoireVariableSync.SyncOneAsync(gameId, variable.id, catalog);
                if (synced.Success) summary.Variables++;
                else summary.Errors.Add($"Variable '{variable.name}': {synced.Error}");
                processed++;
            }

            // A dialog graph can include another row in this batch. The importer removes
            // each successfully written ID so shared and cyclic links are only pulled once.
            var pending = new HashSet<string>(Dialogs.Select(d => d.id), StringComparer.Ordinal);
            var views = new Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject>(StringComparer.Ordinal);
            foreach (var dialog in Dialogs)
            {
                if (Stop($"Syncing dialog '{dialog.name}'…")) return result;
                if (pending.Contains(dialog.id))
                {
                    var synced = await GrimoireDialogImporter.ImportAsync(gameId, dialog.id, null, catalog,
                        syncVariables: false, saveAssets: true, resourceCache: null, sharedViews: views, pendingDialogIds: pending);
                    if (synced.Success) summary.Warnings.AddRange(GrimoireDialogImporter.LastImportNotes);
                    else summary.Errors.Add($"Dialog '{dialog.name}': {synced.Error}");
                }
                processed++;
            }
            summary.Dialogs = Dialogs.Count - pending.Count;

            if (Objects.Count > 0)
            {
                var availableDialogs = GrimoireDialogImporter.FindAllImported().Values
                    .Where(asset => asset.GameId == gameId).ToDictionary(asset => asset.DialogId);
                foreach (var obj in Objects)
                {
                    if (Stop($"Syncing object '{obj.name}'…")) return result;
                    var synced = await GrimoireSyncEverything.SyncObjectAsync(gameId, obj, catalog, availableDialogs, refreshTemplates: false);
                    if (synced.Success) summary.Objects++;
                    else summary.Errors.Add($"Object '{obj.name}': {synced.Error}");
                    processed++;
                }
            }
            if (Objects.Count > 0 && !Stop("Syncing template field definitions..."))
                await GrimoireTemplateSync.RefreshAsync(gameId, context, summary.Warnings.Add);
            return result;
        }
    }
}
