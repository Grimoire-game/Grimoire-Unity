using System;
using UnityEditor;
using UnityEngine;

namespace Grimoire.PluginV2.Editor
{
    /// <summary>Runs one full pull when a signed-in game becomes active and shares its progress with editor views.</summary>
    [InitializeOnLoad]
    internal static class GrimoireContentSync
    {
        private static string SessionKey =>
            $"GrimoireV2_{PlayerSettings.productGUID}_InitialContentSync_TemplateFields";
        private static string LastFullPullKey => SessionKey + "_CompletedContext";

        private static string _runningContext;
        private static string _itemContext;
        private static bool _syncingChanges;

        public static event Action Changed;
        public static event Action Completed;

        public static bool IsRunning { get; private set; }
        internal static bool IsSyncingItem => _itemContext != null;
        internal static bool CanPull => GrimoireSettings.IsConfigured && !IsRunning && !IsSyncingItem &&
            !EditorApplication.isPlayingOrWillChangePlaymode;
        public static float Progress { get; private set; }
        public static string Message { get; private set; }
        public static string Error { get; private set; }
        public static string Warning { get; private set; }
        public static string Summary { get; private set; }

        static GrimoireContentSync()
        {
            GrimoireAuthSession.Changed += OnContextChanged;
            GrimoireSettings.Changed += OnContextChanged;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            EditorApplication.delayCall += CheckInitialSync;
        }

        public static void PullNow()
        {
            if (!CanPull) return;
            var context = CurrentContext();
            SessionState.SetString(SessionKey, context);
            StartSync(context);
        }

        internal static void PullChanges(GrimoireSyncChanges changes)
        {
            if (CanPull && changes.Count > 0) StartSync(CurrentContext(), changes);
        }

        private static void OnContextChanged()
        {
            if (!GrimoireSettings.IsConfigured)
            {
                SessionState.EraseString(SessionKey);
                Changed?.Invoke();
                return;
            }

            EditorApplication.delayCall -= CheckInitialSync;
            EditorApplication.delayCall += CheckInitialSync;
        }

        private static void CheckInitialSync()
        {
            if (!CanPull) return;
            var context = CurrentContext();
            if ((SessionState.GetString(SessionKey, "") == context || EditorPrefs.GetString(LastFullPullKey) == context) &&
                GrimoireStringSync.HasLibraryFor(GrimoireSettings.GameId)) return;
            SessionState.SetString(SessionKey, context);
            StartSync(context);
        }

        internal static bool BeginItemSync()
        {
            if (!CanPull) return false;
            _itemContext = CurrentContext();
            Changed?.Invoke();
            return true;
        }

        internal static void EndItemSync()
        {
            var switchedWorkspace = _itemContext != CurrentContext();
            _itemContext = null;
            Changed?.Invoke();
            if (switchedWorkspace) OnContextChanged();
        }

        internal static bool ItemPullInterrupted => (IsSyncingItem && !CanApply(_itemContext)) ||
            (_syncingChanges && !CanApply(_runningContext));

        internal static bool CanApply(string context) => GrimoireSettings.IsConfigured &&
            !EditorApplication.isPlayingOrWillChangePlaymode && CurrentContext() == context;

        internal static string CurrentContext() =>
            GrimoireSettings.ApiBaseUrl + "|" + GrimoireAuthSession.UserId + "|" +
            GrimoireSettings.CompanyId + "|" + GrimoireSettings.GameId;

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            Changed?.Invoke();
            if (change == PlayModeStateChange.EnteredEditMode)
                EditorApplication.delayCall += CheckInitialSync;
        }

        private static async void StartSync(string context, GrimoireSyncChanges changes = null)
        {
            _runningContext = context;
            _syncingChanges = changes != null;
            IsRunning = true;
            Progress = 0f;
            Message = "Preparing Grimoire content…";
            Error = null;
            Warning = null;
            Summary = null;
            Changed?.Invoke();

            try
            {
                bool ReportProgress(string message, float amount)
                {
                    Message = message;
                    Progress = Mathf.Clamp01(amount);
                    Changed?.Invoke();
                    return !CanApply(context);
                }

                var result = changes == null ? await GrimoireSyncEverything.RunAsync(ReportProgress) :
                    await changes.RunAsync(GrimoireSettings.GameId, ReportProgress);

                if (!result.Success)
                    Error = result.Error ?? "The content pull failed.";
                else if (result.Data.Cancelled)
                    Summary = "Content pull stopped because the workspace or editor mode changed.";
                else
                {
                    Summary = changes == null ? result.Data.ToString() :
                        $"Synced {result.Data.Variables} variables, {result.Data.Dialogs} dialogs and {result.Data.Objects} objects.";
                    if (changes == null && result.Data.Errors.Count == 0 && CurrentContext() == context)
                        EditorPrefs.SetString(LastFullPullKey, context);
                    if (result.Data.Errors.Count > 0)
                        Error = string.Join("\n", result.Data.Errors);
                    if (result.Data.Warnings.Count > 0)
                        Warning = string.Join("\n", result.Data.Warnings);
                    Progress = 1f;
                    Message = result.Data.Errors.Count > 0 ? "Content pull completed with issues" :
                        result.Data.Warnings.Count > 0 ? "Content pull completed with warnings" : "Content is up to date";
                }
            }
            catch (Exception exception)
            {
                Error = exception.Message;
            }
            finally
            {
                IsRunning = false;
                _syncingChanges = false;
                _runningContext = null;
                Changed?.Invoke();
                Completed?.Invoke();
                if (GrimoireSettings.IsConfigured &&
                    (CurrentContext() != context || (changes == null && SessionState.GetString(SessionKey, "") != context)))
                {
                    EditorApplication.delayCall -= CheckInitialSync;
                    EditorApplication.delayCall += CheckInitialSync;
                }
            }
        }

        private static void OnBeforeAssemblyReload()
        {
            if (IsRunning && !_syncingChanges && SessionState.GetString(SessionKey, "") == _runningContext)
                SessionState.EraseString(SessionKey);
        }
    }
}
