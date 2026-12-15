using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Grimoire.PluginV2.Editor
{
    /// <summary>Downloads a source Object View plus every configured locale.</summary>
    internal sealed class GrimoireLocalizedObjectLoader
    {
        private const int MaxConcurrentViews = 3;
        private readonly string _gameId;
        private readonly GrimoireTranslationCatalog _catalog;
        private readonly Action<string> _progress;
        private readonly IReadOnlyDictionary<string, GrimoireDialogAsset> _syncedDialogs;
        private readonly SemaphoreSlim _viewSlots = new SemaphoreSlim(MaxConcurrentViews);
        private readonly Task<ApiResult<string[]>> _locales;

        private GrimoireLocalizedObjectLoader(string gameId, GrimoireTranslationCatalog catalog,
            Action<string> progress, IReadOnlyDictionary<string, GrimoireDialogAsset> syncedDialogs)
        {
            _gameId = gameId;
            _catalog = catalog;
            _progress = progress;
            _syncedDialogs = syncedDialogs;
            _locales = LoadLocalesAsync(gameId, catalog);
        }

        internal sealed class LoadedObject
        {
            public bool IncludesLogic;
            public ObjectViewDocument Source;
            public GrimoireObjectSnapshot Snapshot;
            public readonly List<GrimoireObjectSnapshot> LogicTargets = new List<GrimoireObjectSnapshot>();
        }

        // Full sync already loads all one-hop references through its shared object cache.
        // A single-link refresh needs the same logic targets before replacing the saved data.
        internal static Task<ApiResult<LoadedObject>> LoadForLinkAsync(
            string gameId, string objectId, GrimoireTranslationCatalog catalog = null,
            Action<string> progress = null, IReadOnlyDictionary<string, GrimoireDialogAsset> syncedDialogs = null)
        {
            var loader = new GrimoireLocalizedObjectLoader(gameId, catalog, progress, syncedDialogs);
            return LoadWithTargetsAsync(objectId, (id, logic) => loader.LoadObjectAsync(id, logic, true));
        }

        internal static async Task<ApiResult<LoadedObject>> LoadWithTargetsAsync(
            string objectId, Func<string, bool, Task<ApiResult<LoadedObject>>> load)
        {
            var root = await load(objectId, true);
            if (!root.Success) return root;
            var ids = root.Data.Snapshot.LogicObjectIds()
                .Where(id => !Application.isPlaying || !GrimoireObjectCache.TryGet(id, out _)).ToArray();
            for (var start = 0; start < ids.Length; start += MaxConcurrentViews)
            {
                var batch = ids.Skip(start).Take(MaxConcurrentViews);
                var targets = await Task.WhenAll(batch.Select(id => load(id, false)));
                for (var i = 0; i < targets.Length; i++)
                {
                    var target = targets[i];
                    if (!target.Success)
                        return ApiResult<LoadedObject>.Fail($"Logic target '{ids[start + i]}': {target.Error}", target.Code, target.HttpStatus);
                    root.Data.LogicTargets.Add(target.Data.Snapshot);
                }
            }
            return root;
        }

        public static Task<ApiResult<LoadedObject>> LoadAsync(
            string gameId,
            string objectId,
            GrimoireTranslationCatalog catalog = null,
            Action<string> progress = null,
            bool includeLogic = false,
            IReadOnlyDictionary<string, GrimoireDialogAsset> syncedDialogs = null,
            bool bindLogicDialogs = true) =>
            new GrimoireLocalizedObjectLoader(gameId, catalog, progress, syncedDialogs)
                .LoadObjectAsync(objectId, includeLogic, bindLogicDialogs);

        private async Task<ApiResult<ObjectViewDocument>> DownloadViewAsync(string objectId, string locale, bool includeLogic)
        {
            await _viewSlots.WaitAsync();
            try
            {
                return await GrimoireApiClient.GetObjectViewAsync(_gameId, objectId, locale, includeLogic);
            }
            finally
            {
                _viewSlots.Release();
            }
        }

        private async Task<ApiResult<LoadedObject>> LoadObjectAsync(string objectId, bool includeLogic, bool bindLogicDialogs)
        {
            _progress?.Invoke("Downloading object source...");
            var sourceTask = DownloadViewAsync(objectId, null, includeLogic);
            await Task.WhenAll(sourceTask, _locales);
            var source = await sourceTask;
            if (!source.Success)
            {
                return ApiResult<LoadedObject>.Fail(
                    source.Error, source.Code, source.HttpStatus);
            }
            if (source.Data?.@object == null ||
                !string.Equals(source.Data.@object.id, objectId, StringComparison.OrdinalIgnoreCase))
                return ApiResult<LoadedObject>.Fail("The server returned an unexpected object.", "malformed_response");

            var locales = await _locales;
            if (!locales.Success)
                return ApiResult<LoadedObject>.Fail(locales.Error, locales.Code, locales.HttpStatus);

            var snapshot = GrimoireObjectSnapshotMapper.FromDocument(source.Data);
            if (includeLogic) snapshot.SyncedSourceRevision = source.Data?.@object?.updated_at;
            for (var start = 0; start < locales.Data.Length; start += MaxConcurrentViews)
            {
                var batch = locales.Data.Skip(start).Take(MaxConcurrentViews).ToArray();
                _progress?.Invoke($"Downloading object ({string.Join(", ", batch)})...");
                var results = await Task.WhenAll(batch.Select(language =>
                    DownloadViewAsync(objectId, language, false)));
                for (var i = 0; i < results.Length; i++)
                {
                    var localized = results[i];
                    if (!localized.Success)
                        return ApiResult<LoadedObject>.Fail(
                            $"Could not download object locale '{batch[i]}': {localized.Error}",
                            localized.Code, localized.HttpStatus);
                    if (!string.IsNullOrWhiteSpace(localized.Data?.locale?.resolved))
                        GrimoireObjectSnapshotMapper.MergeLocalizedDocument(snapshot, localized.Data, batch[i]);
                }
            }

            if (bindLogicDialogs && includeLogic && snapshot.Logic?.IsSupported == true)
            {
                var dependencies = await GrimoireLogicDependencies.LoadAsync(
                    _gameId, snapshot, _catalog, _progress, _syncedDialogs);
                if (!dependencies.Success)
                    return ApiResult<LoadedObject>.Fail(dependencies.Error, dependencies.Code, dependencies.HttpStatus);
            }

            return ApiResult<LoadedObject>.Ok(new LoadedObject
            {
                IncludesLogic = includeLogic,
                Source = source.Data,
                Snapshot = snapshot,
            });
        }

        private static async Task<ApiResult<string[]>> LoadLocalesAsync(string gameId, GrimoireTranslationCatalog catalog)
        {
            var languages = catalog?.Languages;
            var sourceLanguage = catalog?.SourceLanguage;
            if (catalog == null)
            {
                var games = await GrimoireApiClient.ListGamesAsync(gameId: gameId);
                if (!games.Success)
                    return ApiResult<string[]>.Fail(games.Error, games.Code, games.HttpStatus);
                var game = games.Data?.FirstOrDefault(entry => entry != null && entry.id == gameId);
                if (game == null)
                    return ApiResult<string[]>.Fail("The selected game is no longer available.", "game_not_found");
                languages = game.languages;
                sourceLanguage = game.default_language?.Trim();
            }
            return ApiResult<string[]>.Ok((languages ?? Array.Empty<string>()).Select(language => language?.Trim())
                .Where(code => !string.IsNullOrEmpty(code) && !string.Equals(code, sourceLanguage, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }
    }
}
