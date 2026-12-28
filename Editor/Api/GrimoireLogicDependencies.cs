using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Grimoire.PluginV2.Editor
{
    internal sealed class GrimoireLogicDependencies
    {
        internal readonly HashSet<string> DialogIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _externalDialogOwners = new HashSet<string>(StringComparer.Ordinal);
        internal bool UsesDialogField { get; private set; }
        internal bool UsesVariables { get; private set; }

        internal void Include(GrimoireObjectSnapshot snapshot, GrimoireObjectLogic.Function fn)
        {
            if (fn == null || !string.IsNullOrEmpty(fn.error)) return;
            foreach (var step in fn.steps ?? Array.Empty<GrimoireObjectLogic.Step>())
            {
                foreach (var dialog in step.dialogs ?? Array.Empty<GrimoireObjectLogic.Dialog>())
                {
                    if (!string.IsNullOrEmpty(dialog.id)) DialogIds.Add(dialog.id);
                    if (string.IsNullOrEmpty(dialog.field)) continue;
                    UsesDialogField = true;
                    if (!string.IsNullOrEmpty(dialog.objectId)) _externalDialogOwners.Add(dialog.objectId);
                }
                var expressions = (step.conditions ?? Array.Empty<GrimoireObjectLogic.Group>())
                    .SelectMany(group => group.terms ?? Array.Empty<GrimoireObjectLogic.Expression>())
                    .Concat(step.sets ?? Array.Empty<GrimoireObjectLogic.Expression>());
                UsesVariables |= expressions.Any(row => row.left.kind == "variable" ||
                    (!row.IsEmptyCheck && row.right.kind == "variable"));
            }
            IncludeFieldDialogs(snapshot, fn, snapshot.ObjectId);
        }

        internal void IncludeFieldDialogs(GrimoireObjectSnapshot owner, GrimoireObjectLogic.Function fn, string receiverId)
        {
            foreach (var step in fn.steps ?? Array.Empty<GrimoireObjectLogic.Step>())
            {
                foreach (var dialog in step.dialogs ?? Array.Empty<GrimoireObjectLogic.Dialog>())
                {
                    var ownerId = string.IsNullOrEmpty(dialog.objectId) ? receiverId : dialog.objectId;
                    if (ownerId == owner.ObjectId && owner.TryGetField(dialog.field, out var source))
                        DialogIds.UnionWith(source.ReferencedIds());
                }
                // A setter can select another dialog for a later step or interaction.
                foreach (var set in step.sets ?? Array.Empty<GrimoireObjectLogic.Expression>())
                {
                    var onOwner = set.left.kind == "field" ? owner.ObjectId == receiverId
                        : set.left.kind == "objectField" && set.left.objectId == owner.ObjectId;
                    if (onOwner && set.right.kind == "string" &&
                        owner.TryGetField(set.left.value, out var field) && field.FieldType == "dialog" &&
                        !string.IsNullOrEmpty(set.right.value)) DialogIds.Add(set.right.value);
                }
            }
        }

        internal static async Task<ApiResult<bool>> LoadAsync(
            string gameId, GrimoireObjectSnapshot snapshot, GrimoireTranslationCatalog catalog,
            Action<string> progress, IReadOnlyDictionary<string, GrimoireDialogAsset> syncedDialogs)
        {
            var dependencies = new GrimoireLogicDependencies();
            foreach (var fn in snapshot.Logic.functions ?? Array.Empty<GrimoireObjectLogic.Function>())
                dependencies.Include(snapshot, fn);
            foreach (var ownerId in dependencies._externalDialogOwners)
            {
                var view = await GrimoireApiClient.GetObjectViewAsync(gameId, ownerId);
                if (!view.Success) return ApiResult<bool>.Fail(view.Error, view.Code, view.HttpStatus);
                var owner = GrimoireObjectSnapshotMapper.FromDocument(view.Data);
                foreach (var fn in snapshot.Logic.functions)
                    if (fn != null && string.IsNullOrEmpty(fn.error))
                        dependencies.IncludeFieldDialogs(owner, fn, snapshot.ObjectId);
            }
            var ids = dependencies.DialogIds;
            var usesVariables = dependencies.UsesVariables;

            // Each dialog import also needs variables and translations. Share those reads across this link.
            var shareDialogData = syncedDialogs == null && ids.Count > 0 && (usesVariables || ids.Count > 1);
            if (shareDialogData && catalog == null)
            {
                var translations = await GrimoireTranslationCatalog.LoadAsync(gameId, progress);
                if (translations.Success) catalog = translations.Data;
            }

            var variablesSynced = false;
            if (syncedDialogs == null && (usesVariables || shareDialogData))
            {
                var variables = await GrimoireVariableSync.SyncAsync(gameId, progress, catalog);
                variablesSynced = variables.Success;
                if (usesVariables && !variables.Success)
                    return ApiResult<bool>.Fail(variables.Error, variables.Code, variables.HttpStatus);
            }

            foreach (var id in ids)
            {
                GrimoireDialogAsset asset;
                if (syncedDialogs == null)
                {
                    var imported = await GrimoireDialogImporter.ImportAsync(gameId, id, progress, catalog,
                        syncVariables: !variablesSynced);
                    if (!imported.Success)
                        return ApiResult<bool>.Fail($"Logic dialog '{id}': {imported.Error}", imported.Code, imported.HttpStatus);
                    asset = imported.Data;
                }
                else if (!syncedDialogs.TryGetValue(id, out asset))
                    return ApiResult<bool>.Fail($"Logic dialog '{id}' was not synced.");
                snapshot.LogicDialogs.Add(asset);
            }

            // A field can change during play. Retain imported alternatives from this game.
            if (dependencies.UsesDialogField)
            {
                var available = syncedDialogs ?? GrimoireDialogImporter.FindAllImported();
                foreach (var asset in available.Values)
                    if (asset && asset.GameId == gameId && ids.Add(asset.DialogId)) snapshot.LogicDialogs.Add(asset);
            }
            return ApiResult<bool>.Ok(true);
        }
    }
}
