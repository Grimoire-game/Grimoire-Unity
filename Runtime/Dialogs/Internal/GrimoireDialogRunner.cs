using System;
using System.Collections.Generic;
using UnityEngine;

namespace Grimoire.PluginV2.Internal
{
    /// <summary>
    /// Walks a <see cref="GrimoireDialogAsset"/> graph. Lines, questions, and
    /// shown context notes wait for input; hidden context notes, conditions,
    /// setters, jumps, and external-dialog nodes are resolved automatically.
    /// <see cref="GrimoireDialogPlayer"/> wraps this.
    /// </summary>
    public sealed class GrimoireDialogRunner
    {
        private const int MaxAutomaticSteps = 512;
        private const string LogPrefix = "[Grimoire Dialog] ";

        // A step dialog shares this runner and player. Only the outermost completion ends playback.
        private sealed class FunctionFrame
        {
            public GrimoireDialogAsset caller;
            public GrimoireDialogLink next;
            public GrimoireObjectLogic.Invocation invocation;
            public GrimoireObjectLink receiver;
            public string name;
        }

        private readonly Stack<FunctionFrame> _calls = new Stack<FunctionFrame>();
        private int _playback;
        private GrimoireObjectLink _startingReceiver;
        private GrimoireObjectLink Receiver => InsideFunction ? _calls.Peek().receiver : _startingReceiver;
        internal bool InsideFunction => _calls.Count > 0;
        private readonly GrimoireDialogVariables _variables;
        private readonly HashSet<string> _pickedOptions = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<GrimoireDialogOption> _visibleOptions = new List<GrimoireDialogOption>();
        private readonly HashSet<string> _warnedOnce = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, object> _objectFieldOverrides = new Dictionary<string, object>(StringComparer.Ordinal);

        public GrimoireDialogRunner(GrimoireDialogVariables variables)
        {
            _variables = variables ?? new GrimoireDialogVariables();
        }

        public GrimoireDialogVariables Variables => _variables;
        public GrimoireDialogAsset CurrentDialog { get; private set; }
        public GrimoireDialogNode CurrentNode { get; private set; }
        public bool IsActive { get; private set; }

        /// <summary>When true, context notes with text stop like a line. When false, they are skipped.</summary>
        public bool ShowContextNotes { get; set; } = true;

        /// <summary>Options on the current question that pass visibility and pick-once rules.</summary>
        public IReadOnlyList<GrimoireDialogOption> VisibleOptions => _visibleOptions;

        /// <summary>Reads type-element and object-field references. Optional; object fields fall back to scene Object Links, then ObjectRuntime.</summary>
        public Func<GrimoireDialogValueRef, object> ReadExternalValue;

        /// <summary>Writes type-element and object-field references. Optional; object fields fall back to scene Object Links, then ObjectRuntime.</summary>
        public Action<GrimoireDialogValueRef, object> WriteExternalValue;

        /// <summary>Raised when the runner stops on a line or question.</summary>
        public event Action<GrimoireDialogNode> NodeEntered;

        public event Action<GrimoireDialogEndReason> Ended;

        public bool Start(GrimoireDialogAsset dialog, string startNode = null) => Start(dialog, startNode, null);

        internal bool Start(GrimoireDialogAsset dialog, string startNode, GrimoireObjectLink receiver)
        {
            if (dialog == null)
            {
                return false;
            }

            _playback++;
            _startingReceiver = receiver;
            _calls.Clear();
            IsActive = true;
            CurrentNode = null;
            CurrentDialog = dialog;
            dialog.SeedFunctionObjects();
            _visibleOptions.Clear();
            _pickedOptions.Clear();

            var target = string.IsNullOrEmpty(startNode) ? DefaultStart(dialog) : startNode;

            return Run(dialog, target);
        }

        /// <summary>Continue past the current line. Ignored on a question that has answers.</summary>
        public void Advance()
        {
            var node = CurrentNode;
            if (node == null)
            {
                return;
            }

            if (node.type == GrimoireDialogNodeType.Question && _visibleOptions.Count > 0)
            {
                Debug.LogWarning(LogPrefix + $"'{node.identifier}' is a question. Call Choose(index) instead of Next().");
                return;
            }

            if (node.type == GrimoireDialogNodeType.End)
            {
                Follow(CurrentDialog, null);
                return;
            }

            Follow(CurrentDialog, node.next);
        }

        /// <summary>Pick an answer by its index in <see cref="VisibleOptions"/>.</summary>
        public void Choose(int visibleIndex)
        {
            var node = CurrentNode;
            if (node == null || node.type != GrimoireDialogNodeType.Question)
            {
                Debug.LogWarning(LogPrefix + "Choose() was called, but the current line is not a question.");
                return;
            }

            if (visibleIndex < 0 || visibleIndex >= _visibleOptions.Count)
            {
                Debug.LogWarning(LogPrefix + $"Choice {visibleIndex} does not exist. There are {_visibleOptions.Count} choices.");
                return;
            }

            var dialog = CurrentDialog;
            var option = _visibleOptions[visibleIndex];
            if (node.pickOnce)
            {
                _pickedOptions.Add(PickKey(dialog, node, option));
            }

            ApplyAction(option.action, dialog, $"{node.identifier} (answer {visibleIndex + 1})");
            Follow(dialog, option.link);
        }

        public void Stop()
        {
            if (IsActive)
            {
                Finish(GrimoireDialogEndReason.Stopped);
            }
        }

        private void Follow(GrimoireDialogAsset from, GrimoireDialogLink link)
        {
            if (!TryResolve(from, link, out var dialog, out var identifier, out var reason))
            {
                if (reason == GrimoireDialogEndReason.Completed && InsideFunction)
                    Run(null, null);
                else
                    Finish(reason);
                return;
            }

            Run(dialog, identifier);
        }

        private bool Run(GrimoireDialogAsset dialog, string identifier)
        {
            var playback = _playback;
            CurrentNode = null;
            for (var step = 0; step < MaxAutomaticSteps; step++)
            {
                GrimoireDialogLink next;
                if (dialog == null)
                {
                    var frame = _calls.Peek();
                    var progress = frame.invocation.Next(out dialog, out identifier);
                    if (playback != _playback) return false;
                    if (progress == GrimoireObjectLogic.Progress.Dialog)
                    {
                        if (string.IsNullOrEmpty(identifier))
                            identifier = DefaultStart(dialog);
                        continue;
                    }
                    _calls.Pop();
                    if (progress == GrimoireObjectLogic.Progress.Completed && frame.receiver)
                        frame.receiver.NotifyFunctionCompleted(frame.name);
                    if (playback != _playback) return false;
                    dialog = frame.caller;
                    next = frame.next;
                }
                else
                {
                    if (dialog != CurrentDialog) dialog.SeedFunctionObjects();
                    CurrentDialog = dialog;
                    var node = dialog.FindNode(identifier);
                    if (node == null)
                    {
                        Debug.LogWarning(LogPrefix + $"Node '{identifier}' was not found in '{dialog.DisplayName}'. Re-import the dialog from Grimoire Connect.");
                        Finish(GrimoireDialogEndReason.MissingTarget);
                        return false;
                    }

                    switch (node.type)
                    {
                        case GrimoireDialogNodeType.Line:
                        case GrimoireDialogNodeType.Question:
                            // A variable branch is never spoken. Older imports can label it as a
                            // line; still resolve it when it carries branches.
                            if (HasBranches(node))
                            {
                                next = ResolveCondition(dialog, node);
                                break;
                            }

                            Show(dialog, node);
                            return true;

                        case GrimoireDialogNodeType.End:
                            if (!string.IsNullOrEmpty(node.text))
                            {
                                Show(dialog, node);
                                return true;
                            }

                            next = null;
                            break;

                        case GrimoireDialogNodeType.FunctionCall:
                            if (BeginFunction(dialog, node, playback))
                            {
                                dialog = null;
                                continue;
                            }
                            next = node.next;
                            break;

                        case GrimoireDialogNodeType.Context:
                            if (ShowContextNotes && HasReadableText(node))
                            {
                                Show(dialog, node);
                                return true;
                            }

                            next = node.next;
                            break;

                        case GrimoireDialogNodeType.Setter:
                            ApplyAction(node.setter, dialog, node.identifier);
                            next = node.next;
                            break;

                        case GrimoireDialogNodeType.Condition:
                            next = ResolveCondition(dialog, node);
                            break;

                        default:
                            next = node.next;
                            break;
                    }
                }

                if (playback != _playback) return false;
                if (!TryResolve(dialog, next, out dialog, out identifier, out var reason))
                {
                    if (reason == GrimoireDialogEndReason.Completed && InsideFunction)
                    {
                        dialog = null;
                        continue;
                    }
                    Finish(reason);
                    return false;
                }
            }

            if (playback != _playback) return false;
            Debug.LogWarning(LogPrefix + "Stopped after too many automatic steps. The dialog probably loops through condition or setter nodes without a line in between.");
            Finish(GrimoireDialogEndReason.MissingTarget);
            return false;
        }

        private bool BeginFunction(GrimoireDialogAsset dialog, GrimoireDialogNode node, int playback)
        {
            var call = node.functionCall;
            if (string.IsNullOrWhiteSpace(call?.objectId)) return false;
            var definition = dialog.FunctionObject(call.objectId);
            var logic = definition?.Logic;
            var function = logic?.FindFunction(call.functionName);
            if (logic?.IsSupported != true || function == null || !string.IsNullOrEmpty(function.error)) return false;
            if (!GrimoireDialogObjectResolver.TryFindLogicTarget(Receiver, call.objectId, out var link, out var live))
            {
                WarnOnce("call:" + call.objectId, $"Cannot resolve a unique receiver for '{function.name}' on '{call.objectId}'.");
                return false;
            }
            if (link && link.CustomFunctionsOnly)
            {
                link.NotifyFunctionCompleted(function.name);
                return false;
            }
            _calls.Push(new FunctionFrame
            {
                caller = dialog, next = node.next, receiver = link, name = function.name,
                invocation = new GrimoireObjectLogic.Invocation(link, live, definition, function, () => _playback != playback)
            });
            return true;
        }

        private static string DefaultStart(GrimoireDialogAsset dialog) =>
            !string.IsNullOrEmpty(dialog.StartingNode) ? dialog.StartingNode :
            dialog.Nodes.Count > 0 ? dialog.Nodes[0]?.identifier : null;

        private bool TryResolve(
            GrimoireDialogAsset from,
            GrimoireDialogLink link,
            out GrimoireDialogAsset dialog,
            out string identifier,
            out GrimoireDialogEndReason failReason)
        {
            dialog = from;
            identifier = null;
            failReason = GrimoireDialogEndReason.Completed;

            if (link == null || link.IsEmpty)
            {
                return false;
            }

            if (!link.IsExternal)
            {
                identifier = link.nextNode;
                return true;
            }

            var target = from.FindLinkedDialog(link.nextDialogId);
            if (target == null)
            {
                Debug.LogWarning(LogPrefix + $"'{from.DisplayName}' jumps to dialog '{link.nextDialogId}', which is not imported. Update the dialog in Grimoire Connect to import it.");
                failReason = GrimoireDialogEndReason.MissingTarget;
                return false;
            }

            dialog = target;
            identifier = string.IsNullOrEmpty(link.nextDialogNode) ? DefaultStart(target) : link.nextDialogNode;

            return true;
        }

        private void Show(GrimoireDialogAsset dialog, GrimoireDialogNode node)
        {
            CurrentDialog = dialog;
            CurrentNode = node;

            _visibleOptions.Clear();
            if (node.type == GrimoireDialogNodeType.Question && node.options != null)
            {
                foreach (var option in node.options)
                {
                    if (option == null)
                    {
                        continue;
                    }

                    if (option.visibleWhen != null && option.visibleWhen.IsSet && !Evaluate(option.visibleWhen, dialog))
                    {
                        continue;
                    }

                    if (node.pickOnce && !option.alwaysAvailable && _pickedOptions.Contains(PickKey(dialog, node, option)))
                    {
                        continue;
                    }

                    _visibleOptions.Add(option);
                }
            }

            NodeEntered?.Invoke(node);
        }

        /// <summary>
        /// <paramref name="text"/> with its inline object-field tokens replaced by the
        /// field values, read the same way conditions read them.
        /// </summary>
        public string ResolveText(
            GrimoireDialogAsset dialog,
            GrimoireDialogNode node,
            string text,
            string languageCode = null)
        {
            return GrimoireDialogTextTokens.Replace(
                text,
                node?.textRefs,
                reference => ReadDisplayText(reference, dialog, languageCode));
        }

        private string ReadDisplayText(
            GrimoireDialogValueRef reference,
            GrimoireDialogAsset dialog,
            string languageCode)
        {
            if (_objectFieldOverrides.TryGetValue(ObjectFieldKey(reference), out var overridden))
            {
                return ToDisplayText(overridden);
            }

            if (ReadExternalValue != null)
            {
                var provided = ReadExternalValue(reference);
                if (provided != null)
                {
                    return ToDisplayText(provided);
                }
            }

            string sceneName = null;
            if (GrimoireDialogObjectResolver.TryFindLink(reference, out _, out var snapshot))
            {
                if (GrimoireDialogObjectResolver.TryFindField(snapshot, reference, out var field))
                {
                    return GrimoireDialogObjectResolver.ToDisplayText(field, languageCode);
                }

                sceneName = snapshot?.DisplayName;
            }

            if (GrimoireDialogExportBridge.TryReadObjectField(reference, out var fromExport))
            {
                return ToDisplayText(fromExport);
            }

            if (reference.authoredValue != null && reference.authoredValue.HasValue)
            {
                return reference.GetAuthoredDisplayText(languageCode);
            }

            var fallback = !string.IsNullOrEmpty(reference.objectName) ? reference.objectName : sceneName ?? "";
            WarnOnce("text:" + ObjectFieldKey(reference),
                $"A text in '{(dialog != null ? dialog.DisplayName : "?")}' shows {GrimoireDialogObjectResolver.Describe(reference)}, " +
                $"but no value is available, so it shows '{fallback}'. Update the dialog in Grimoire Connect. {AddLinkHint(reference)}");
            return fallback;
        }

        private static string ToDisplayText(object value)
        {
            if (value is System.Collections.IEnumerable list && !(value is string))
            {
                var parts = new List<string>();
                foreach (var item in list)
                {
                    parts.Add(GrimoireDialogConditions.AsString(item));
                }

                return string.Join(", ", parts);
            }

            return GrimoireDialogConditions.AsString(value);
        }

        private void Finish(GrimoireDialogEndReason reason)
        {
            _playback++;
            IsActive = false;
            _calls.Clear();
            CurrentNode = null;
            _visibleOptions.Clear();
            Ended?.Invoke(reason);
        }

        private static bool HasReadableText(GrimoireDialogNode node)
        {
            if (!string.IsNullOrWhiteSpace(node.text))
            {
                return true;
            }

            if (node.translations == null)
            {
                return false;
            }

            foreach (var translation in node.translations)
            {
                if (translation != null && !string.IsNullOrWhiteSpace(translation.text))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasBranches(GrimoireDialogNode node)
        {
            return node.conditionBranches != null && node.conditionBranches.Count > 0;
        }

        private GrimoireDialogLink ResolveCondition(GrimoireDialogAsset dialog, GrimoireDialogNode node)
        {
            object subject = null;
            List<string> entries = null;
            if (node.conditionBranches != null && node.conditionBranches.Count > 0)
            {
                foreach (var branch in node.conditionBranches)
                {
                    if (branch == null)
                    {
                        continue;
                    }

                    bool matches;
                    if (GrimoireDialogObjectResolver.IsObjectField(node.conditionSubjectRef) &&
                        GrimoireDialogConditions.IsCollectionOperator(branch.op))
                    {
                        entries = entries ?? ReadCollection(node.conditionSubjectRef);
                        matches = GrimoireDialogConditions.MatchesCollection(entries, branch.op, branch.value?.textValue);
                    }
                    else
                    {
                        subject = subject ?? ResolveConditionSubject(dialog, node);
                        matches = GrimoireDialogConditions.Compare(subject, CompareValue(branch, dialog), branch.op);
                    }

                    if (matches)
                    {
                        if (branch.link != null && !branch.link.IsEmpty)
                        {
                            return branch.link;
                        }

                        WarnOnce("nolink:" + dialog.DialogId + "/" + node.identifier,
                            $"Variable branch '{DescribeSubject(node)}' in '{dialog.DisplayName}' matched " +
                            $"'{branch.op}', but that branch is not connected. " +
                            "Connect it in Grimoire, then click Update on the dialog.");
                        return node.next != null && !node.next.IsEmpty ? node.next : null;
                    }
                }

                return node.next;
            }

            return GrimoireDialogConditions.ToBool(ResolveConditionSubject(dialog, node)) ? node.whenTrue : node.whenFalse;
        }

        private List<string> ReadCollection(GrimoireDialogValueRef reference)
        {
            if (string.IsNullOrEmpty(reference.objectId) || string.IsNullOrEmpty(reference.fieldId)) return null;
            if (GrimoireDialogObjectResolver.TryFindLogicTarget(Receiver, reference.objectId, out _, out var snapshot))
                return snapshot.CollectionEntries(reference.fieldId);
            return reference.hasAuthoredCollection ? reference.authoredEntries : null;
        }

        private object ResolveConditionSubject(GrimoireDialogAsset dialog, GrimoireDialogNode node)
        {
            var declared = dialog.FindVariable(node.conditionVariable);
            var checkName = node.conditionCheckVariable;
            var checkRef = node.conditionCheckRef;
            if (declared != null &&
                (declared.type == "range" || declared.type == "range-selector") &&
                ((checkRef != null && checkRef.IsSet) || !string.IsNullOrEmpty(checkName)))
            {
                return checkRef != null && checkRef.IsSet
                    ? ResolveRef(checkRef, dialog)
                    : _variables.Get(dialog, checkName);
            }

            if (node.conditionSubjectRef != null && node.conditionSubjectRef.IsSet)
            {
                return ResolveRef(node.conditionSubjectRef, dialog);
            }

            var name = !string.IsNullOrEmpty(node.conditionVariable) ? node.conditionVariable : checkName;
            return _variables.Get(dialog, name);
        }

        private object CompareValue(GrimoireDialogConditionBranch branch, GrimoireDialogAsset dialog)
        {
            object compare = null;
            if (branch.valueRef != null && branch.valueRef.IsSet)
            {
                compare = ResolveRef(branch.valueRef, dialog);
            }

            if (compare == null && branch.value != null && branch.value.HasValue)
            {
                compare = branch.value.ToObject();
            }

            return compare;
        }

        private bool Evaluate(GrimoireDialogCondition condition, GrimoireDialogAsset dialog)
        {
            var subject = condition.subjectRef != null && condition.subjectRef.IsSet
                ? ResolveRef(condition.subjectRef, dialog)
                : _variables.Get(dialog, condition.variable);
            var compare = condition.valueRef != null && condition.valueRef.IsSet
                ? ResolveRef(condition.valueRef, dialog)
                : condition.value?.ToObject();
            return GrimoireDialogConditions.Compare(subject, compare, condition.op);
        }

        private void ApplyAction(GrimoireDialogVariableAction action, GrimoireDialogAsset dialog, string where)
        {
            if (action == null || !action.IsSet)
            {
                return;
            }

            var incoming = action.valueRef != null && action.valueRef.IsSet
                ? ResolveRef(action.valueRef, dialog)
                : action.value?.ToObject();

            var target = action.targetRef;
            if (target != null && target.IsSet && target.source != GrimoireDialogValueRef.SourceDialogVariable)
            {
                if (target.source == GrimoireDialogValueRef.SourceLiteral)
                {
                    return;
                }

                var current = ResolveRef(target, dialog);
                var updated = GrimoireDialogConditions.ComputeNext(current, incoming, action.op);

                if (WriteExternalValue != null)
                {
                    WriteExternalValue(target, updated);
                    if (target.source == GrimoireDialogValueRef.SourceObjectField)
                    {
                        _objectFieldOverrides[ObjectFieldKey(target)] = updated;
                    }

                    return;
                }

                if (target.source == GrimoireDialogValueRef.SourceTypeElement && GrimoireVariables.IsAvailable)
                {
                    GrimoireVariables.SetValue(target.elementId, updated);
                    return;
                }

                if (target.source != GrimoireDialogValueRef.SourceObjectField)
                {
                    WarnOnce("write:" + target.source + ":" + target.typeId + target.elementId,
                        $"A setter writes to a Grimoire {Describe(target)}. {MissingVariablesHint()}");
                    return;
                }

                if (GrimoireDialogObjectResolver.TryWrite(target, updated, $"Dialog '{dialog.DisplayName}' / {where}"))
                {
                    _objectFieldOverrides.Remove(ObjectFieldKey(target));
                    return;
                }

                // No Object Link in the scene: remember the value for this run so later
                // conditions see the change even when the export is missing too.
                _objectFieldOverrides[ObjectFieldKey(target)] = updated;
                if (!GrimoireDialogExportBridge.TryWriteObjectField(target, updated))
                {
                    WarnOnce("write:object_field:" + ObjectFieldKey(target),
                        $"A setter writes to {GrimoireDialogObjectResolver.Describe(target)}, but no Object Link for it is in the scene. " +
                        $"The change only lasts for this dialog run. {AddLinkHint(target)}");
                }

                return;
            }

            var name = target != null && target.IsSet ? target.variableName : action.variable;
            var value = GrimoireDialogConditions.ComputeNext(_variables.Get(dialog, name), incoming, action.op);
            _variables.Set(dialog, name, value, action.enforceRange);
        }

        private object ResolveRef(GrimoireDialogValueRef reference, GrimoireDialogAsset dialog)
        {
            switch (reference.source)
            {
                case GrimoireDialogValueRef.SourceLiteral:
                    return reference.literal?.ToObject();
                case GrimoireDialogValueRef.SourceDialogVariable:
                    return _variables.Get(dialog, reference.variableName);
            }

            if (reference.source == GrimoireDialogValueRef.SourceObjectField &&
                _objectFieldOverrides.TryGetValue(ObjectFieldKey(reference), out var overridden))
            {
                return overridden;
            }

            if (ReadExternalValue != null)
            {
                var provided = ReadExternalValue(reference);
                if (provided != null)
                {
                    return provided;
                }
            }

            if (reference.source == GrimoireDialogValueRef.SourceObjectField)
            {
                return ResolveObjectField(reference);
            }

            if (reference.source == GrimoireDialogValueRef.SourceTypeElement)
            {
                var fromVariables = GrimoireVariables.GetValue(reference.elementId);
                if (fromVariables != null)
                {
                    return fromVariables;
                }
            }

            if (reference.authoredValue != null && reference.authoredValue.HasValue)
            {
                return reference.authoredValue.ToObject();
            }

            if (ReadExternalValue == null)
            {
                WarnOnce("read:" + reference.source + ":" + reference.typeId + reference.elementId,
                    $"A condition reads a Grimoire {Describe(reference)}. {MissingVariablesHint()} It counts as empty for now.");
            }

            return null;
        }

        private static string MissingVariablesHint()
        {
            return GrimoireVariables.IsAvailable
                ? "The synced variables do not contain it. Click Sync variables in Grimoire Connect > Dialogs, " +
                  "or assign GrimoireDialogPlayer.ReadExternalValue / WriteExternalValue."
                : "Click Sync variables in Grimoire Connect > Dialogs so the dialog can use Grimoire variables, " +
                  "or assign GrimoireDialogPlayer.ReadExternalValue / WriteExternalValue.";
        }

        // Scene Object Link first, then the export's ObjectRuntime, then the library value baked in at import.
        private object ResolveObjectField(GrimoireDialogValueRef reference)
        {
            var warnKey = "read:object_field:" + ObjectFieldKey(reference);
            var linkFound = GrimoireDialogObjectResolver.TryFindLink(reference, out _, out var snapshot);
            if (linkFound)
            {
                if (GrimoireDialogObjectResolver.TryFindField(snapshot, reference, out var field))
                {
                    return GrimoireDialogObjectResolver.ToValue(field);
                }

                WarnOnce(warnKey,
                    $"The Object Link for {GrimoireDialogObjectResolver.Describe(reference)} is in the scene, but its snapshot has no such field. " +
                    "Select the Object Link and click Refresh so the snapshot includes the field. The dialog uses the library value for now.");
            }

            if (GrimoireDialogExportBridge.TryReadObjectField(reference, out var fromExport))
            {
                return fromExport;
            }

            if (reference.authoredValue != null && reference.authoredValue.HasValue)
            {
                if (!linkFound)
                {
                    WarnOnce(warnKey,
                        $"No Object Link for {GrimoireDialogObjectResolver.Describe(reference)} is in the scene, so the dialog uses the value from the Grimoire library " +
                        $"({reference.authoredValue}). {AddLinkHint(reference)}");
                }

                return reference.authoredValue.ToObject();
            }

            WarnOnce(warnKey,
                $"A condition reads {GrimoireDialogObjectResolver.Describe(reference)}, but no value is available. {AddLinkHint(reference)} It counts as empty for now.");
            return null;
        }

        private static string ObjectFieldKey(GrimoireDialogValueRef reference)
        {
            return (reference.objectId ?? "") + "\n" + (reference.fieldId ?? "");
        }

        private static string AddLinkHint(GrimoireDialogValueRef reference)
        {
            var key = !string.IsNullOrEmpty(reference.objectKey) ? reference.objectKey
                : !string.IsNullOrEmpty(reference.objectName) ? reference.objectName
                : reference.objectId;
            return $"Add an Object Link for '{key}' to the scene (select the dialog asset > Required Grimoire objects > Add to scene), " +
                   "or assign GrimoireDialogPlayer.ReadExternalValue / WriteExternalValue.";
        }

        private static string DescribeSubject(GrimoireDialogNode node)
        {
            var subject = node.conditionSubjectRef;
            if (subject != null && subject.IsSet)
            {
                return !string.IsNullOrEmpty(subject.label) ? subject.label : subject.variableName;
            }

            return string.IsNullOrEmpty(node.conditionVariable) ? node.identifier : node.conditionVariable;
        }

        private void WarnOnce(string key, string message)
        {
            if (_warnedOnce.Add(key))
            {
                Debug.LogWarning(LogPrefix + message);
            }
        }

        private static string Describe(GrimoireDialogValueRef reference)
        {
            var kind = reference.source == GrimoireDialogValueRef.SourceObjectField ? "object field" : "type element";
            return string.IsNullOrEmpty(reference.label) ? kind : $"{kind} ('{reference.label}')";
        }

        private static string PickKey(GrimoireDialogAsset dialog, GrimoireDialogNode node, GrimoireDialogOption option)
        {
            var optionKey = string.IsNullOrEmpty(option.id) ? option.text : option.id;
            return dialog.DialogId + "/" + node.identifier + "/" + optionKey;
        }
    }
}
