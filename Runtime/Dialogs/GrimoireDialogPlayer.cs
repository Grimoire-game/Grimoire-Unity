using System;
using System.Collections.Generic;
using Grimoire.PluginV2.Internal;
using UnityEngine;
using UnityEngine.Events;

namespace Grimoire.PluginV2
{
    /// <summary>
    /// Plays Grimoire dialogs. One player in the scene plays every dialog; pass
    /// the dialog asset in from your own code:
    ///
    /// <code>
    /// public GrimoireDialogAsset bedDialog;          // drag in from Assets/GrimoireDialogs
    ///
    /// GrimoireDialogPlayer.Main.StartDialog(bedDialog);
    /// GrimoireDialogPlayer.Main.Next();              // continue after a normal line
    /// GrimoireDialogPlayer.Main.Choose(0);           // pick an answer on a question
    /// GrimoireDialogPlayer.Main.Stop();              // end early
    /// </code>
    ///
    /// Listen to <see cref="OnLine"/>, <see cref="OnChoices"/>, and
    /// <see cref="OnDialogEnded"/> to drive your own UI, or use the
    /// <see cref="GrimoireDialogView"/> that Grimoire Connect sets up for you.
    /// To read the current line from anywhere without a player reference, use
    /// <see cref="GrimoireDialog"/>.
    /// </summary>
    [AddComponentMenu("Grimoire/Grimoire Dialog Player")]
    public class GrimoireDialogPlayer : MonoBehaviour
    {
        [Tooltip("Language code, e.g. 'de'. Leave empty to use the Connect language in the editor and the export language in builds.")]
        public string language = "";

        [Tooltip("Keep variable values after a dialog ends. Off = every run starts from the values authored in Grimoire.")]
        public bool keepVariablesBetweenRuns;

        [Tooltip("Show context notes as lines with no speaker; continue past them with Next(). Off = context notes are skipped.")]
        public bool showContextNotes = true;

        [Tooltip("When a dialog starts, log one warning listing the Grimoire objects it reads that have no Object Link in the scene.")]
        public bool warnAboutMissingObjects = true;

        [Header("Events")]
        [Tooltip("A normal line is shown. Call Next() to continue.")]
        public UnityEvent<DialogLine> OnLine = new UnityEvent<DialogLine>();

        [Tooltip("A question is shown. Call Choose(index) with one of line.Choices.")]
        public UnityEvent<DialogLine> OnChoices = new UnityEvent<DialogLine>();

        public UnityEvent OnDialogStarted = new UnityEvent();
        public UnityEvent OnDialogEnded = new UnityEvent();

        private GrimoireDialogVariables _variables;
        private GrimoireDialogRunner _runner;
        private bool _switching;
        private Action<GrimoireDialogEndReason> _onPlaybackEnded;
        private readonly Dictionary<GrimoireDialogAsset, string> _checkedObjects = new Dictionary<GrimoireDialogAsset, string>();

        /// <summary>The dialog player in the scene (the last one enabled).</summary>
        public static GrimoireDialogPlayer Main { get; private set; }

        /// <summary>True while a dialog is running.</summary>
        public bool IsPlaying => _runner != null && _runner.IsActive;

        /// <summary>The dialog playing right now (a linked dialog once the story jumps there), or null.</summary>
        public GrimoireDialogAsset CurrentDialog => IsPlaying ? _runner.CurrentDialog : null;

        /// <summary>The asset passed to the last <see cref="StartDialog"/> call.</summary>
        public GrimoireDialogAsset LastStartedDialog { get; private set; }

        /// <summary>The line on screen right now, or null when nothing is playing.</summary>
        public DialogLine CurrentLine { get; private set; }

        /// <summary>Why the last dialog ended.</summary>
        public GrimoireDialogEndReason LastEndReason { get; private set; }

        /// <summary>
        /// Optional: supply values for conditions that read a Grimoire type element
        /// or object field (for example from your save game). Return null if unknown;
        /// object fields then come from the Grimoire Object Link in the scene, the
        /// imported export's ObjectRuntime, or the library value baked in at import.
        /// </summary>
        public Func<GrimoireDialogValueRef, object> ReadExternalValue
        {
            get => Runner.ReadExternalValue;
            set => Runner.ReadExternalValue = value;
        }

        /// <summary>
        /// Optional: apply setters that write to a Grimoire type element or object field.
        /// Without it, object fields are written to the Grimoire Object Link in the scene,
        /// or to the imported export's ObjectRuntime.
        /// </summary>
        public Action<GrimoireDialogValueRef, object> WriteExternalValue
        {
            get => Runner.WriteExternalValue;
            set => Runner.WriteExternalValue = value;
        }

        internal GrimoireDialogRunner Runner
        {
            get
            {
                EnsureRunner();
                return _runner;
            }
        }

        private void OnEnable()
        {
            Main = this;
            GrimoireLocalization.LanguageChanged -= Refresh;
            GrimoireLocalization.LanguageChanged += Refresh;
        }

        private void OnDisable()
        {
            _onPlaybackEnded = null;
            GrimoireLocalization.LanguageChanged -= Refresh;
            if (Main == this)
            {
                Main = null;
            }
        }

        /// <summary>
        /// Play <paramref name="dialog"/> from its starting node. A dialog that is
        /// already playing is stopped first.
        /// </summary>
        public void StartDialog(GrimoireDialogAsset dialog)
        {
            StartDialog(dialog, null);
        }

        /// <summary>
        /// Play <paramref name="dialog"/> from a specific node identifier. Pass null
        /// or an empty string to use the dialog's starting node. Automatic nodes
        /// (conditions, setters and jumps) continue to their next playable node.
        /// </summary>
        public void StartDialog(GrimoireDialogAsset dialog, string startNode) => StartDialog(dialog, startNode, null);

        internal void StartDialog(GrimoireDialogAsset dialog, string startNode, Action<GrimoireDialogEndReason> onEnded,
            GrimoireObjectLink receiver = null)
        {
            if (dialog == null)
            {
                Debug.LogWarning("[Grimoire Dialog] StartDialog was called without a dialog. Pass an asset from " +
                                 "Assets/GrimoireDialogs (import dialogs in Grimoire Connect > Dialogs).", this);
                return;
            }

            if (!string.IsNullOrEmpty(startNode) && dialog.FindNode(startNode) == null)
            {
                Debug.LogWarning($"[Grimoire Dialog] Node '{startNode}' was not found in '{dialog.DisplayName}'.", this);
                return;
            }

            EnsureRunner();
            if (IsPlaying)
            {
                var interrupted = LastStartedDialog;
                _switching = true;
                _runner.Stop();
                _switching = false;
                if (!keepVariablesBetweenRuns && interrupted != null && interrupted != dialog)
                {
                    _variables.Reset(interrupted);
                }
            }

            _onPlaybackEnded = onEnded;
            LastStartedDialog = dialog;
            CurrentLine = null;
            if (warnAboutMissingObjects)
            {
                WarnAboutMissingObjects(dialog);
            }

            OnDialogStarted.Invoke();
            GrimoireDialog.RaiseStarted(this, dialog);
            _runner.ShowContextNotes = showContextNotes;
            _runner.Start(dialog, startNode, receiver);
        }

        /// <summary>
        /// The Grimoire objects and fields <paramref name="dialog"/> (and the dialogs
        /// it jumps to) read or write, so you can check them before playing.
        /// </summary>
        public static List<GrimoireDialogObjectRequirement> GetRequiredObjects(GrimoireDialogAsset dialog, bool includeLinkedDialogs = true)
        {
            return GrimoireDialogObjectRequirements.Collect(dialog, includeLinkedDialogs);
        }

        // Once per asset import, so a dialog that is started repeatedly does not spam the console.
        private void WarnAboutMissingObjects(GrimoireDialogAsset dialog)
        {
            var stamp = dialog.ImportedAt ?? "";
            if (_checkedObjects.TryGetValue(dialog, out var seen) && seen == stamp)
            {
                return;
            }

            _checkedObjects[dialog] = stamp;
            var report = GrimoireDialogObjectRequirements.BuildMissingReport(dialog, GrimoireDialogObjectRequirements.Collect(dialog));
            if (!string.IsNullOrEmpty(report))
            {
                Debug.LogWarning("[Grimoire Dialog] " + report, this);
            }
        }

        /// <summary>Continue after a normal line.</summary>
        public void Next()
        {
            if (IsPlaying)
            {
                _runner.ShowContextNotes = showContextNotes;
                _runner.Advance();
            }
        }

        /// <summary>Pick an answer. Use the index from <see cref="DialogLine.Choices"/>.</summary>
        public void Choose(int choiceIndex)
        {
            if (IsPlaying)
            {
                _runner.ShowContextNotes = showContextNotes;
                _runner.Choose(choiceIndex);
            }
        }

        /// <summary>End the dialog now.</summary>
        public void Stop()
        {
            if (IsPlaying)
            {
                _runner.Stop();
            }
        }

        /// <summary>Set a variable of the dialog that is playing, e.g. SetVariable("hasKey", true).</summary>
        public void SetVariable(string variableName, object value)
        {
            SetVariable(CurrentDialogOrLast(), variableName, value);
        }

        /// <summary>Set a variable of <paramref name="dialog"/>, e.g. before starting it.</summary>
        public void SetVariable(GrimoireDialogAsset dialog, string variableName, object value)
        {
            if (dialog != null)
            {
                Runner.Variables.Set(dialog, variableName, value);
            }
        }

        /// <summary>Read a variable of the dialog that is playing, e.g. GetVariable&lt;bool&gt;("hasKey").</summary>
        public T GetVariable<T>(string variableName)
        {
            return GetVariable<T>(CurrentDialogOrLast(), variableName);
        }

        /// <summary>Read a variable of <paramref name="dialog"/>.</summary>
        public T GetVariable<T>(GrimoireDialogAsset dialog, string variableName)
        {
            var value = dialog != null ? Runner.Variables.Get(dialog, variableName) : null;
            return GrimoireDialogConditions.ConvertTo<T>(value);
        }

        /// <summary>Show the current line again, e.g. after changing <see cref="language"/>.</summary>
        public void Refresh()
        {
            if (IsPlaying)
            {
                PublishCurrentNode();
            }
        }

        private GrimoireDialogAsset CurrentDialogOrLast()
        {
            return CurrentDialog != null ? CurrentDialog : LastStartedDialog;
        }

        private void EnsureRunner()
        {
            if (_runner != null)
            {
                return;
            }

            _variables = new GrimoireDialogVariables();
            _runner = new GrimoireDialogRunner(_variables);
            _runner.NodeEntered += _ => PublishCurrentNode();
            _runner.Ended += HandleEnded;
        }

        private void PublishCurrentNode()
        {
            var node = _runner.CurrentNode;
            if (node == null)
            {
                return;
            }

            CurrentLine = BuildLine(_runner.CurrentDialog, node, _runner.VisibleOptions);
            if (CurrentLine.IsChoice)
            {
                OnChoices.Invoke(CurrentLine);
            }
            else
            {
                OnLine.Invoke(CurrentLine);
            }

            GrimoireDialog.RaiseLineShown(CurrentLine);
        }

        private void HandleEnded(GrimoireDialogEndReason reason)
        {
            var completed = _onPlaybackEnded;
            _onPlaybackEnded = null;
            LastEndReason = reason;
            CurrentLine = null;

            // Reset on end rather than on start, so SetVariable(dialog, ...) before StartDialog still applies.
            if (!keepVariablesBetweenRuns && !_switching)
            {
                _variables.Reset();
            }

            OnDialogEnded.Invoke();
            GrimoireDialog.RaiseEnded(this, reason);
            completed?.Invoke(reason);
        }

        private DialogLine BuildLine(GrimoireDialogAsset current, GrimoireDialogNode node, IReadOnlyList<GrimoireDialogOption> options)
        {
            var activeLanguage = GrimoireDialogLocalization.ResolveLanguage(language);

            var choices = new List<DialogChoice>(options.Count);
            for (var i = 0; i < options.Count; i++)
            {
                var option = options[i];
                choices.Add(new DialogChoice(
                    i,
                    _runner.ResolveText(
                        current,
                        node,
                        GrimoireDialogLocalization.Text(option.text, option.translations, activeLanguage, current.SourceLanguage),
                        activeLanguage),
                    option.id,
                    option.stringId));
            }

            var isContext = node.type == GrimoireDialogNodeType.Context;
            var isLast = !_runner.InsideFunction &&
                (node.type == GrimoireDialogNodeType.End || (choices.Count == 0 && node.next.IsEmpty));
            var hasPrompt = !string.IsNullOrEmpty(node.stringId) || !string.IsNullOrEmpty(node.text) ||
                node.translations?.Count > 0;
            var prompt = hasPrompt
                ? GrimoireDialogLocalization.Text(node.text, node.translations, activeLanguage, current.SourceLanguage)
                : "";
            return new DialogLine(
                current,
                node.identifier,
                isContext ? "" : ResolveSpeakerName(node, activeLanguage),
                isContext ? "" : node.speakerId,
                _runner.ResolveText(current, node, prompt, activeLanguage),
                isContext ? "" : GrimoireDialogLocalization.Voice(node.voiceUrl, node.translations, activeLanguage),
                choices,
                isLast,
                node,
                activeLanguage);
        }

        private static string ResolveSpeakerName(
            GrimoireDialogNode node,
            string languageCode)
        {
            if (node == null || string.IsNullOrEmpty(node.speakerId))
            {
                return node?.speakerName ?? "";
            }

            return GrimoireDialogObjectResolver.TryFindLink(
                    node.speakerId, node.speakerId, out _, out var snapshot)
                ? snapshot.GetDisplayName(languageCode)
                : node.speakerName ?? "";
        }

    }
}
