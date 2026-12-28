using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Grimoire.PluginV2.Editor
{
    // Discover dialog -> function -> dialog edges in the importer's existing graph walk,
    // so recursive calls and ordinary jumps share the same visited set.
    internal sealed class GrimoireDialogCallDependencies
    {
        private readonly Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject> _views;
        private readonly Func<string, bool, Task<ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>>> _load;
        private readonly Dictionary<string, GrimoireLogicDependencies> _functions = new Dictionary<string, GrimoireLogicDependencies>();
        private readonly Dictionary<string, HashSet<string>> _objectsByDialog = new Dictionary<string, HashSet<string>>();

        internal GrimoireDialogCallDependencies(Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject> views,
            Func<string, bool, Task<ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>>> load)
        {
            _views = views;
            _load = load;
        }

        private async Task<ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>> Load(string id, bool logic)
        {
            if (_views.TryGetValue(id, out var view) && view != null && (!logic || view.IncludesLogic))
                return ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>.Ok(view);
            var result = await _load(id, logic);
            if (result.Success) _views[id] = result.Data;
            return result;
        }

        internal async Task<ApiResult<HashSet<string>>> DiscoverAsync(string dialogId, List<DialogNodeDto> nodes)
        {
            var dialogs = new HashSet<string>(StringComparer.Ordinal);
            var objects = _objectsByDialog[dialogId] = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Queue<(string objectId, string functionName)>();
            var visited = new HashSet<(string, string)>();
            foreach (var node in nodes)
                if (node.type == "function-call" && !string.IsNullOrWhiteSpace(node.functionCall?.objectId))
                    pending.Enqueue((node.functionCall.objectId, node.functionCall.functionName));
            while (pending.Count > 0)
            {
                var call = pending.Dequeue();
                if (!visited.Add(call)) continue;
                var loaded = await Load(call.objectId, true);
                if (!loaded.Success)
                {
                    if (loaded.HttpStatus == 404)
                    {
                        GrimoireDialogImporter.LastImportNotes.Add($"Called object '{call.objectId}' was not found.");
                        continue;
                    }
                    return ApiResult<HashSet<string>>.Fail(loaded.Error, loaded.Code, loaded.HttpStatus);
                }

                objects.Add(call.objectId);
                var snapshot = loaded.Data.Snapshot;
                var function = snapshot.Logic?.FindFunction(call.functionName);
                if (snapshot.Logic?.IsSupported != true || function == null || !string.IsNullOrEmpty(function.error)) continue;
                if (!_functions.TryGetValue(call.objectId, out var dependencies))
                    _functions[call.objectId] = dependencies = new GrimoireLogicDependencies();
                dependencies.Include(snapshot, function);
                foreach (var step in function.steps ?? Array.Empty<GrimoireObjectLogic.Step>())
                    foreach (var nested in step.calls ?? Array.Empty<GrimoireDialogFunctionCall>())
                        if (!string.IsNullOrWhiteSpace(nested?.objectId))
                            pending.Enqueue((nested.objectId, nested.functionName));
                foreach (var id in snapshot.LogicObjectIds(function))
                var ids = snapshot.LogicObjectIds(function).Concat(snapshot.Fields
                    .SelectMany(field => field.References)
                    .Where(reference => reference.HasId && reference.CanLoadAsObject)
                    .Select(reference => reference.Id)).Distinct();
                foreach (var id in ids)
                {
                    objects.Add(id);
                    var target = await Load(id, false);
                    if (!target.Success) return ApiResult<HashSet<string>>.Fail(target.Error, target.Code, target.HttpStatus);
                    dependencies.IncludeFieldDialogs(target.Data.Snapshot, function, snapshot.ObjectId);
                }
                dialogs.UnionWith(dependencies.DialogIds);
            }
            return ApiResult<HashSet<string>>.Ok(dialogs);
        }

        // A later import can introduce a dialog that a live field selects during playback.
        internal static bool AddDialogFieldChoices(GrimoireDialogAsset caller, List<GrimoireDialogAsset> added)
        {
            if (added.Count == 0) return false;
            var changed = false;
            foreach (var node in caller.Nodes)
            {
                if (node?.type != GrimoireDialogNodeType.FunctionCall || node.functionCall == null) continue;
                var receiver = caller.FunctionObject(node.functionCall.objectId);
                var function = receiver?.Logic?.FindFunction(node.functionCall.functionName);
                if (function?.steps == null || !function.steps.Any(step =>
                    step.dialogs?.Any(dialog => !string.IsNullOrEmpty(dialog.field)) == true)) continue;
                foreach (var asset in added)
                {
                    if (asset.GameId != caller.GameId || receiver.LogicDialogs.Contains(asset)) continue;
                    receiver.LogicDialogs.Add(asset);
                    changed = true;
                }
            }
            return changed;
        }

        internal void Bind(string gameId, Dictionary<string, GrimoireDialogAsset> imported,
            Dictionary<string, GrimoireDialogAsset> available)
        {
            var targets = _functions.ToDictionary(pair => pair.Key, pair => available.Values
                .Where(asset => asset.GameId == gameId && (pair.Value.UsesDialogField || pair.Value.DialogIds.Contains(asset.DialogId)))
                .ToList());
            foreach (var pair in imported)
            {
                var objects = new List<GrimoireObjectSnapshot>();
                foreach (var id in _objectsByDialog[pair.Key])
                {
                    var snapshot = _views[id].Snapshot;
                    if (targets.TryGetValue(id, out var dialogs))
                    {
                        // Each caller owns its bindings, even when a batch shares the downloaded view.
                        snapshot = snapshot.Copy();
                        snapshot.LogicDialogs = new List<GrimoireDialogAsset>(dialogs);
                    }
                    objects.Add(snapshot);
                }
                pair.Value.SetFunctionObjects(objects);
            }
        }
    }
}
