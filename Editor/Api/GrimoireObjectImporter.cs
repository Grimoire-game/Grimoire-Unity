using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Grimoire.PluginV2.Editor
{
    internal static class GrimoireObjectImporter
    {
        internal const string AssetsFolder = "Assets/GrimoireObjects";

        internal static IEnumerable<GrimoireObjectAsset> FindAll(string gameId)
        {
            foreach (var guid in AssetDatabase.FindAssets("t:" + nameof(GrimoireObjectAsset), new[] { "Assets" }))
            {
                var asset = AssetDatabase.LoadAssetAtPath<GrimoireObjectAsset>(AssetDatabase.GUIDToAssetPath(guid));
                if (asset && !string.IsNullOrEmpty(asset.ObjectId) && (string.IsNullOrEmpty(gameId) || asset.GameId == gameId))
                    yield return asset;
            }
        }

        internal static async Task<ApiResult<List<ObjectSummary>>> ListAllAsync(
            Func<int, int, Task<ApiResult<ObjectSummary[]>>> list, Func<bool> interrupted)
        {
            const int pageSize = 50;
            var objects = new List<ObjectSummary>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var offset = 0; ; offset += pageSize)
            {
                if (interrupted()) return ApiResult<List<ObjectSummary>>.Fail("Object sync interrupted.");
                var result = await list(pageSize, offset);
                if (!result.Success) return ApiResult<List<ObjectSummary>>.Fail(result.Error, result.Code, result.HttpStatus);
                var page = result.Data ?? Array.Empty<ObjectSummary>();
                var previousCount = objects.Count;
                objects.AddRange(page.Where(item => !string.IsNullOrEmpty(item?.id) && seen.Add(item.id)));
                if (page.Length < pageSize) return ApiResult<List<ObjectSummary>>.Ok(objects);
                if (objects.Count == previousCount) return ApiResult<List<ObjectSummary>>.Fail("The object directory repeated a page.");
            }
        }

        internal static async Task<ApiResult<ObjectViewDocument>> ImportOneAsync(string gameId, ObjectSummary item,
            GrimoireTranslationCatalog catalog, IReadOnlyDictionary<string, GrimoireDialogAsset> dialogs,
            Action<string> progress = null, bool refreshTemplates = true)
        {
            var context = GrimoireContentSync.CurrentContext();
            var errors = new List<string>();
            var docs = await ImportAsync(gameId, new[] { item },
                id => GrimoireLocalizedObjectLoader.LoadAsync(gameId, id, catalog, progress, includeLogic: true, syncedDialogs: dialogs),
                (message, fraction) =>
                {
                    progress?.Invoke(message);
                    return !GrimoireContentSync.CanApply(context) || gameId != GrimoireSettings.GameId;
                }, errors.Add, message => Debug.LogWarning("[Grimoire] " + message));
            if (!GrimoireContentSync.CanApply(context)) return ApiResult<ObjectViewDocument>.Fail("The workspace or editor mode changed during sync.");
            if (errors.Count > 0) return ApiResult<ObjectViewDocument>.Fail(string.Join("\n", errors));
            if (refreshTemplates && docs.ContainsKey(item.id))
                await GrimoireTemplateSync.RefreshAsync(gameId, context, message => Debug.LogWarning("[Grimoire] " + message));
            return docs.TryGetValue(item.id, out var source) ? ApiResult<ObjectViewDocument>.Ok(source) :
                ApiResult<ObjectViewDocument>.Fail("The object import was interrupted.");
        }

        // Read each source once. Create assets before wiring references so forward and cyclic
        // references resolve to the same persistent Unity objects.
        internal static async Task<Dictionary<string, ObjectViewDocument>> ImportAsync(
            string gameId, IReadOnlyList<ObjectSummary> requested,
            Func<string, Task<ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>>> download,
            Func<string, float, bool> interrupted, Action<string> failure, Action<string> warning)
        {
            var assets = FindAll(gameId).ToDictionary(a => a.ObjectId, StringComparer.OrdinalIgnoreCase);
            var pending = new List<ObjectSummary>(requested);
            var requestedIds = new HashSet<string>(requested.Select(item => item.id), StringComparer.OrdinalIgnoreCase);
            var queued = new HashSet<string>(requestedIds, StringComparer.OrdinalIgnoreCase);
            var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in assets.Values)
                if (!string.IsNullOrEmpty(asset.ObjectKey)) byKey[asset.ObjectKey] = asset.ObjectId;
            foreach (var item in requested)
                if (!string.IsNullOrEmpty(item.code_id)) byKey[item.code_id] = item.id;

            var loaded = new Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject>(StringComparer.OrdinalIgnoreCase);
            var dependencies = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var saved = new Dictionary<string, ObjectViewDocument>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < pending.Count; index++)
            {
                var item = pending[index];
                if (interrupted($"Importing object {index + 1}/{pending.Count}: {item.name ?? item.id}", (float)index / pending.Count))
                    return saved;
                var result = await download(item.id);
                if (!result.Success)
                {
                    failure($"Object '{item.name ?? item.id}': {result.Error}");
                    continue;
                }

                loaded[item.id] = result.Data;
                var refs = new List<string>();
                dependencies[item.id] = refs;
                foreach (var reference in result.Data.Snapshot.CollectObjectReferences())
                {
                    var id = reference.Id;
                    if (string.IsNullOrEmpty(id) && !byKey.TryGetValue(reference.CodeId, out id))
                    {
                        var resolved = await GrimoireObjectKeyResolver.ResolveAsync(gameId, reference.CodeId);
                        if (!resolved.Success)
                        {
                            warning($"Object '{item.name ?? item.id}' references '{reference.CodeId}': {resolved.Error}");
                            continue;
                        }
                        byKey[reference.CodeId] = id = resolved.Data;
                    }
                    if (string.Equals(item.id, id, StringComparison.OrdinalIgnoreCase)) continue;
                    refs.Add(id);
                    if ((requestedIds.Contains(item.id) || !assets.ContainsKey(id)) && queued.Add(id))
                        pending.Add(new ObjectSummary { id = id, name = reference.Name });
                }
            }

            if (interrupted("Saving imported objects…", 1f)) return saved;
            // Another editor action may have imported or moved an asset while the network reads were pending.
            assets = FindAll(gameId).ToDictionary(a => a.ObjectId, StringComparer.OrdinalIgnoreCase);
            bool removed;
            do
            {
                removed = false;
                foreach (var id in loaded.Keys.ToArray())
                {
                    var missing = loaded[id].Snapshot.LogicObjectIds().FirstOrDefault(target =>
                        !loaded.ContainsKey(target) && !assets.ContainsKey(target));
                    if (missing == null) continue;
                    failure($"Object '{id}' requires missing logic target '{missing}'.");
                    loaded.Remove(id);
                    dependencies.Remove(id);
                    removed = true;
                }
            } while (removed);

            foreach (var pair in loaded)
            {
                var data = pair.Value;
                var isNew = !assets.TryGetValue(pair.Key, out var asset);
                if (isNew) asset = ScriptableObject.CreateInstance<GrimoireObjectAsset>();
                asset.SetData(gameId, data.Snapshot, GrimoireLinkedFieldStore.EditableFieldTemplates(data.Source));
                if (isNew)
                {
                    if (!AssetDatabase.IsValidFolder(AssetsFolder)) AssetDatabase.CreateFolder("Assets", "GrimoireObjects");
                    var name = Regex.Replace(data.Snapshot.Name ?? "", @"[^\p{L}\p{N}_\- ]+", "_").Trim();
                    if (string.IsNullOrEmpty(name)) name = "Object";
                    var path = AssetDatabase.GenerateUniqueAssetPath($"{AssetsFolder}/{name}.asset");
                    AssetDatabase.CreateAsset(asset, path);
                    assets.Add(pair.Key, asset);
                }
                saved.Add(pair.Key, data.Source);
            }
            foreach (var pair in dependencies)
            {
                var asset = assets[pair.Key];
                var references = new List<GrimoireObjectAsset>();
                foreach (var id in pair.Value)
                {
                    if (assets.TryGetValue(id, out var target)) references.Add(target);
                    else warning($"Object '{asset.DisplayName}' references '{id}', which could not be imported.");
                }
                asset.SetReferences(references);
                EditorUtility.SetDirty(asset);
                AssetDatabase.SaveAssetIfDirty(asset);
            }
            return saved;
        }
    }
}
