using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Grimoire.PluginV2.Editor
{
    /// <summary>Coordinates a complete pull of every Grimoire item used by this project.</summary>
    public static class GrimoireSyncEverything
    {
        private const int DialogPageSize = 50;
        private const int MaxDialogPages = 200;

        public sealed class Summary
        {
            public int Strings;
            public int Variables;
            public int Dialogs;
            public int TextLinks;
            public int Objects;
            public int NestedObjects;
            public int Skipped;
            public int Failed;
            public bool Cancelled;
            public readonly List<string> Errors = new List<string>();
            public readonly List<string> Warnings = new List<string>();

            internal void AddImportedDialog(string dialogName, IEnumerable<string> notes)
            {
                Dialogs++;
                foreach (var note in notes)
                    Warnings.Add($"Dialog '{dialogName}': {note}");
            }

            public override string ToString()
            {
                var result =
                    $"Updated {Strings} strings, {Variables} variable library, {Dialogs} dialogs, " +
                    $"{TextLinks} text links, {Objects} objects and {NestedObjects} nested objects.";
                if (Skipped > 0)
                {
                    result += $" Skipped {Skipped}.";
                }

                if (Failed > 0)
                {
                    result += $" Failed {Failed}.";
                }

                if (Warnings.Count > 0)
                {
                    result += $" Warnings {Warnings.Count}.";
                }

                if (Cancelled)
                {
                    result += " Cancelled.";
                }

                return result;
            }
        }

        /// <param name="progress">
        /// Receives stage text and progress (0..1). Return true to cancel.
        /// </param>
        public static async Task<ApiResult<Summary>> RunAsync(
            Func<string, float, bool> progress = null)
        {
            if (!GrimoireSettings.IsConfigured)
            {
                return ApiResult<Summary>.Fail(
                    "Sign in and choose a workspace first.", "not_configured");
            }

            if (!await GrimoireAuthSession.EnsureFreshTokenAsync())
            {
                return ApiResult<Summary>.Fail(
                    "Your Grimoire session has expired. Sign in again.",
                    "missing_credentials");
            }

            var summary = new Summary();
            var gameId = GrimoireSettings.GameId;

            if (Cancelled(progress, "Downloading languages and translations...", 0.02f, summary))
            {
                return ApiResult<Summary>.Ok(summary);
            }

            var catalogResult = await GrimoireTranslationCatalog.LoadAsync(
                gameId, message => progress?.Invoke(message, 0.05f));
            if (!catalogResult.Success)
            {
                return ApiResult<Summary>.Fail(
                    catalogResult.Error, catalogResult.Code, catalogResult.HttpStatus);
            }

            var catalog = catalogResult.Data;
            summary.Strings = GrimoireStringSync.Apply(catalog);
            if (Cancelled(progress, "Syncing variables...", 0.12f, summary))
            {
                Finish(summary);
                return ApiResult<Summary>.Ok(summary);
            }

            var variables = await GrimoireVariableSync.SyncAsync(
                gameId,
                message => progress?.Invoke(message, 0.16f),
                catalog,
                saveAssets: false);
            if (variables.Success)
            {
                summary.Variables = 1;
            }
            else
            {
                AddFailure(summary, "Variables", variables.Error);
            }

            var dialogs = new List<DialogSummary>();
            var dialogIds = new HashSet<string>(StringComparer.Ordinal);
            var dialogListingFailed = false;
            for (var page = 0; page < MaxDialogPages; page++)
            {
                if (Cancelled(progress, $"Finding game dialogs (page {page + 1})...",
                    Portion(0.18f, 0.04f, page, MaxDialogPages), summary))
                {
                    Finish(summary);
                    return ApiResult<Summary>.Ok(summary);
                }

                var listed = await GrimoireApiClient.ListDialogsAsync(
                    gameId, null, DialogPageSize, page * DialogPageSize);
                if (!listed.Success)
                {
                    AddFailure(summary, "Listing dialogs", listed.Error);
                    dialogListingFailed = true;
                    break;
                }

                var pageItems = listed.Data ?? Array.Empty<DialogSummary>();
                foreach (var dialog in pageItems)
                {
                    if (dialog != null && !string.IsNullOrEmpty(dialog.id) &&
                        dialogIds.Add(dialog.id))
                        dialogs.Add(dialog);
                }

                if (pageItems.Length < DialogPageSize) break;
                if (page == MaxDialogPages - 1)
                {
                    AddFailure(summary, "Listing dialogs", "The dialog list exceeded 10,000 items.");
                    dialogListingFailed = true;
                }
            }

            if (dialogListingFailed)
            {
                foreach (var asset in GrimoireDialogImporter.FindAllImported().Values)
                {
                    if (asset != null && asset.GameId == gameId &&
                        !string.IsNullOrEmpty(asset.DialogId) && dialogIds.Add(asset.DialogId))
                        dialogs.Add(new DialogSummary { id = asset.DialogId, name = asset.DisplayName });
                }
            }

            var dialogCache = new Dictionary<string, DialogResource>(StringComparer.Ordinal);
            var dialogObjectViews = new Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject>(StringComparer.Ordinal);
            var syncedDialogs = new Dictionary<string, GrimoireDialogAsset>(StringComparer.Ordinal);
            for (var i = 0; i < dialogs.Count; i++)
            {
                var dialog = dialogs[i];
                var dialogName = string.IsNullOrEmpty(dialog.name) ? dialog.id : dialog.name;
                if (Cancelled(
                        progress,
                        $"Syncing dialog {i + 1}/{dialogs.Count}: {dialogName}",
                        Portion(0.22f, 0.18f, i, dialogs.Count),
                        summary))
                {
                    Finish(summary);
                    return ApiResult<Summary>.Ok(summary);
                }

                var imported = await GrimoireDialogImporter.ImportAsync(
                    gameId,
                    dialog.id,
                    null,
                    catalog,
                    syncVariables: false,
                    saveAssets: false,
                    resourceCache: dialogCache,
                    sharedViews: dialogObjectViews);
                if (imported.Success)
                {
                    syncedDialogs[dialog.id] = imported.Data;
                    summary.AddImportedDialog(dialogName, GrimoireDialogImporter.LastImportNotes);
                }
                else
                {
                    AddFailure(summary, $"Dialog '{dialogName}'", imported.Error);
                }
            }

            var openedScenes = OpenUnloadedProjectScenes(summary);
            var textLinks = CollectTextLinks();
            for (var i = 0; i < textLinks.Count; i++)
            {
                var link = textLinks[i];
                if (Cancelled(
                        progress,
                        $"Updating text link {i + 1}/{textLinks.Count}: {link.TextCode}",
                        Portion(0.4f, 0.15f, i, textLinks.Count),
                        summary))
                {
                    SaveAndClose(openedScenes, summary);
                    Finish(summary);
                    return ApiResult<Summary>.Ok(summary);
                }

                var key = !string.IsNullOrEmpty(link.CachedStringId)
                    ? link.CachedStringId
                    : link.TextCode;
                if (!catalog.TryResolve(key, out var resource))
                {
                    summary.Skipped++;
                    summary.Errors.Add($"Text link '{link.TextCode}' was not found.");
                    continue;
                }

                GrimoireTextLinkStore.ApplyFromResource(
                    link, resource, preserveLocalEdits: true);
                summary.TextLinks++;
            }

            var objectLinks = CollectObjectLinks();
            var objectCache =
                new Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject>(
                    StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < objectLinks.Count; i++)
            {
                var link = objectLinks[i];
                if (link == null || !link.IsLinked) continue;
                var objectKey = link.ObjectKey;
                if (Cancelled(
                        progress,
                        $"Updating object {i + 1}/{objectLinks.Count}: {(link.HasKey ? objectKey : link.CachedObjectId)}",
                        Portion(0.55f, 0.4f, i, objectLinks.Count),
                        summary))
                {
                    SaveAndClose(openedScenes, summary);
                    Finish(summary);
                    return ApiResult<Summary>.Ok(summary);
                }

                var objectId = link.CachedObjectId;
                if (string.IsNullOrWhiteSpace(objectId))
                {
                    var resolved = await GrimoireObjectKeyResolver.ResolveAsync(
                        gameId, objectKey);
                    if (link == null || link.ObjectKey != objectKey || link.CachedObjectId != objectId) continue;
                    if (!resolved.Success)
                    {
                        AddFailure(summary, $"Object '{link.ObjectKey}'", resolved.Error);
                        continue;
                    }

                    objectId = resolved.Data;
                    link.CachedObjectId = objectId;
                    EditorUtility.SetDirty(link);
                }

                var refreshed = await LoadObjectCached(
                    gameId, objectId, catalog, objectCache, syncedDialogs);
                if (link == null || link.CachedObjectId != objectId) continue;
                if (!refreshed.Success)
                {
                    AddFailure(summary, $"Object '{link.ObjectKey}'", refreshed.Error);
                    continue;
                }

                GrimoireLinkedFieldStore.ApplyFromDocument(
                    link,
                    refreshed.Data.Source,
                    preserveLocalEdits: true,
                    localizedSnapshot: CloneSnapshot(refreshed.Data.Snapshot));
                if (refreshed.Data.Source?.@object != null)
                {
                    GrimoireObjectKeyResolver.RememberSummary(
                        gameId, refreshed.Data.Source.@object);
                }

                summary.Objects++;
                foreach (var reference in link.ApiSnapshot.CollectObjectReferences())
                {
                    var nestedId = reference.Id;
                    if (string.IsNullOrEmpty(nestedId) && reference.HasKey)
                    {
                        var resolved = await GrimoireObjectKeyResolver.ResolveAsync(
                            gameId, reference.CodeId);
                        if (link == null || link.CachedObjectId != objectId) break;
                        if (!resolved.Success)
                        {
                            AddFailure(
                                summary,
                                $"Nested object '{reference.CodeId}'",
                                resolved.Error);
                            continue;
                        }

                        nestedId = resolved.Data;
                    }

                    if (string.IsNullOrEmpty(nestedId) ||
                        string.Equals(
                            nestedId,
                            link.ApiSnapshot.ObjectId,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var nested = await LoadObjectCached(
                        gameId, nestedId, catalog, objectCache, syncedDialogs);
                    if (link == null || link.CachedObjectId != objectId) break;
                    if (nested.Success)
                    {
                        link.RememberNestedSnapshot(CloneSnapshot(nested.Data.Snapshot));
                        summary.NestedObjects++;
                    }
                    else
                    {
                        AddFailure(summary, $"Nested object '{nestedId}'", nested.Error);
                    }
                }
            }

            SaveAndClose(openedScenes, summary);
            progress?.Invoke("Saving synced content...", 0.97f);
            Finish(summary);
            progress?.Invoke("Sync complete", 1f);
            return ApiResult<Summary>.Ok(summary);
        }

        private static async Task<ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>>
            LoadObjectCached(
                string gameId,
                string objectId,
                GrimoireTranslationCatalog catalog,
                Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject> cache,
                Dictionary<string, GrimoireDialogAsset> syncedDialogs)
        {
            if (string.IsNullOrEmpty(objectId))
            {
                return ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>.Fail(
                    "The object has no id.", "missing_parameter");
            }

            if (cache.TryGetValue(objectId, out var cached))
            {
                return ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>.Ok(cached);
            }

            var loaded = await GrimoireLocalizedObjectLoader.LoadAsync(
                gameId, objectId, catalog, includeLogic: true, syncedDialogs: syncedDialogs);
            if (loaded.Success)
            {
                cache[objectId] = loaded.Data;
            }

            return loaded;
        }

        internal static bool MatchesObject(GrimoireObjectLink link, ObjectSummary item)
        {
            if (link == null || item == null || string.IsNullOrEmpty(item.id)) return false;
            return !string.IsNullOrEmpty(link.CachedObjectId)
                ? string.Equals(link.CachedObjectId, item.id, StringComparison.OrdinalIgnoreCase)
                : link.HasKey && string.Equals(link.ObjectKey, item.code_id, StringComparison.OrdinalIgnoreCase);
        }

        internal static async Task<ApiResult<ObjectViewDocument>> SyncSceneObjectAsync(string gameId, ObjectSummary item)
        {
            var context = GrimoireContentSync.CurrentContext();
            if (!await GrimoireAuthSession.EnsureFreshTokenAsync())
                return ApiResult<ObjectViewDocument>.Fail("Your Grimoire session has expired. Sign in again.");
            var links = new List<GrimoireObjectLink>();
            GrimoireGameEngineDirtyTracker.CollectSceneLinks(links);
            var targets = links.Where(link => MatchesObject(link, item)).ToList();
            if (targets.Count == 0) return ApiResult<ObjectViewDocument>.Fail("No matching links in open scenes.");

            var loaded = await GrimoireLocalizedObjectLoader.LoadAsync(gameId, item.id, includeLogic: true);
            if (!loaded.Success)
                return ApiResult<ObjectViewDocument>.Fail(loaded.Error, loaded.Code, loaded.HttpStatus);
            if (!GrimoireContentSync.CanApply(context))
                return ApiResult<ObjectViewDocument>.Fail("The workspace or editor mode changed during sync.");
            targets.RemoveAll(link => !MatchesObject(link, item) || !link.gameObject.scene.isLoaded);
            if (targets.Count == 0) return ApiResult<ObjectViewDocument>.Fail("The scene links changed during sync.");

            foreach (var link in targets)
            {
                Undo.RecordObject(link, "Sync Grimoire object");
                link.CachedObjectId = item.id;
                GrimoireLinkedFieldStore.ApplyFromDocument(link, loaded.Data.Source,
                    preserveLocalEdits: true, localizedSnapshot: CloneSnapshot(loaded.Data.Snapshot));
                PrefabUtility.RecordPrefabInstancePropertyModifications(link);
                GrimoireObjectCache.Register(link);
            }
            GrimoireObjectCache.NotifyUpdated();
            GrimoireObjectKeyResolver.RememberSummary(gameId, loaded.Data.Source.@object);
            return ApiResult<ObjectViewDocument>.Ok(loaded.Data.Source);
        }

        private static GrimoireObjectSnapshot CloneSnapshot(
            GrimoireObjectSnapshot snapshot)
        {
            return snapshot == null
                ? new GrimoireObjectSnapshot()
                : JsonUtility.FromJson<GrimoireObjectSnapshot>(
                    JsonUtility.ToJson(snapshot));
        }

        private static void Finish(Summary summary)
        {
            AssetDatabase.SaveAssets();
            GrimoireVariables.Reload();
            GrimoireStrings.Reload();
            GrimoireObjectCache.NotifyUpdated();
            GrimoireLinkedFieldStore.NotifyExternalChange();
            GrimoireLocalization.NotifyLanguageChanged();
            SceneView.RepaintAll();
        }

        private static List<GrimoireTextLink> CollectTextLinks()
        {
            var result = new List<GrimoireTextLink>();
            GrimoireTextLinkStore.CollectSceneLinks(result);
            AddPrefabComponents(result);
            return Distinct(result);
        }

        private static List<Scene> OpenUnloadedProjectScenes(Summary summary)
        {
            var opened = new List<Scene>();
            var originalActive = SceneManager.GetActiveScene();
            var loadedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.IsValid() && !string.IsNullOrEmpty(scene.path))
                {
                    loadedPaths.Add(scene.path);
                }
            }

            foreach (var guid in AssetDatabase.FindAssets("t:Scene", new[] { "Assets" }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || loadedPaths.Contains(path))
                {
                    continue;
                }

                try
                {
                    var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                    if (scene.IsValid())
                    {
                        opened.Add(scene);
                    }
                }
                catch (Exception exception)
                {
                    AddFailure(summary, $"Scene '{path}'", exception.Message);
                }
            }

            if (originalActive.IsValid() && originalActive.isLoaded)
            {
                SceneManager.SetActiveScene(originalActive);
            }

            return opened;
        }

        private static void SaveAndClose(List<Scene> scenes, Summary summary)
        {
            if (scenes == null)
            {
                return;
            }

            foreach (var scene in scenes)
            {
                if (!scene.IsValid() || !scene.isLoaded)
                {
                    continue;
                }

                var canClose = true;
                try
                {
                    if (scene.isDirty && !EditorSceneManager.SaveScene(scene))
                    {
                        canClose = false;
                        AddFailure(summary, $"Scene '{scene.path}'", "Unity could not save the scene.");
                    }
                }
                catch (Exception exception)
                {
                    canClose = false;
                    AddFailure(summary, $"Scene '{scene.path}'", exception.Message);
                }

                if (canClose)
                {
                    EditorSceneManager.CloseScene(scene, removeScene: true);
                }
            }
        }

        internal static List<GrimoireObjectLink> CollectObjectLinks()
        {
            var result = new List<GrimoireObjectLink>();
            GrimoireGameEngineDirtyTracker.CollectSceneLinks(result);
            AddPrefabComponents(result);
            result.RemoveAll(link => link == null || !link.IsLinked);
            return Distinct(result);
        }

        private static void AddPrefabComponents<T>(List<T> destination) where T : Component
        {
            foreach (var guid in AssetDatabase.FindAssets("t:Prefab"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                {
                    continue;
                }

                var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (root == null)
                {
                    continue;
                }

                destination.AddRange(root.GetComponentsInChildren<T>(true));
            }
        }

        internal static List<T> Distinct<T>(IEnumerable<T> items) where T : UnityEngine.Object
        {
            var result = new List<T>();
            var ids = new HashSet<UnityObjectId>();
            foreach (var item in items)
            {
                if (item != null && ids.Add(UnityObjectId.Of(item)))
                {
                    result.Add(item);
                }
            }

            return result;
        }

        private static bool Cancelled(
            Func<string, float, bool> progress,
            string message,
            float amount,
            Summary summary)
        {
            if (progress == null || !progress(message, amount))
            {
                return false;
            }

            summary.Cancelled = true;
            return true;
        }

        private static float Portion(float start, float length, int index, int count) =>
            count <= 0 ? start + length : start + length * index / count;

        private static void AddFailure(Summary summary, string item, string error)
        {
            summary.Failed++;
            summary.Errors.Add($"{item}: {error ?? "Unknown error"}");
        }
    }
}
