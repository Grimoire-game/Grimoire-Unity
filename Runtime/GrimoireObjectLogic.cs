using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Grimoire.PluginV2.Internal;
using UnityEngine;

namespace Grimoire.PluginV2
{
    // Serializable wire format shared by the API response and the offline snapshot.
    [Serializable]
    public sealed class GrimoireObjectLogic
    {
        public int version;
        public bool IsSupported => version >= 1 && version <= 7;
        public Function[] functions;

        /// <summary>A public authored function finished, including calls on objects outside the scene.</summary>
        public static event Action<GrimoireObjectSnapshot, string> FunctionCompleted;

        [Serializable] public sealed class Function
        {
            public string name;
            public string error;
            public Step[] steps;
        }

        [Serializable] public sealed class Step
        {
            public int depth;
            public Group[] conditions;
            public string[] joins;
            public Dialog[] dialogs;
            public Expression[] sets;
            public GrimoireDialogFunctionCall[] calls;
        }

        [Serializable] public sealed class Group
        {
            public Expression[] terms;
            public string[] joins;
        }

        [Serializable] public sealed class Expression
        {
            public Operand left;
            public string op;
            public Operand right;

            internal bool IsEmptyCheck => op == "is_empty" || op == "is_not_empty";
        }

        [Serializable] public sealed class Operand
        {
            public string kind;
            public string value;
            public string objectId;
        }

        [Serializable] public sealed class Dialog
        {
            public string id;
            public string field;
            public string objectId;
            public string start;
        }

        internal Function FindFunction(string name)
        {
            var lookup = NormalizeName(name);
            return string.IsNullOrEmpty(lookup) ? null : Array.Find(functions ?? Array.Empty<Function>(),
                f => f != null && string.Equals(NormalizeName(f.name), lookup, StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizeName(string name)
        {
            name = name?.Trim();
            return name != null && name.EndsWith("()", StringComparison.Ordinal)
                ? name.Substring(0, name.Length - 2).TrimEnd() : name;
        }

        internal bool Trigger(GrimoireObjectLink link, Function function, Action completed)
        {
            if (!IsSupported)
            {
                if (version != 0) Debug.LogWarning($"[Grimoire Logic] Unsupported logic version {version} on '{link.ObjectKey}'.", link);
                return false;
            }
            var invocation = new Invocation(link, link.ApiSnapshot, link.ApiSnapshot, function);
            return Advance();

            bool Advance()
            {
                var progress = invocation.Next(out var dialog, out var start);
                if (progress == Progress.Failed) return false;
                if (progress == Progress.Completed)
                {
                    completed?.Invoke();
                    return true;
                }
                var player = GrimoireDialogPlayer.Main;
                if (!player) return invocation.Fail("The scene needs a Grimoire Dialog Player.");
                if (player.IsPlaying) return false;
                player.StartDialog(dialog, start, reason =>
                {
                    if (reason == GrimoireDialogEndReason.Completed) Advance();
                }, link);
                return true;
            }
        }

        internal static bool ValueIsEmpty(object value)
        {
            if (value == null) return true;
            if (value is string text)
            {
                var plain = Regex.Replace(text, "<[^>]*>", " ");
                return string.IsNullOrWhiteSpace(plain.Replace("&nbsp;", " ").Replace("&#160;", " "));
            }
            if (value is IList entries)
            {
                foreach (var entry in entries)
                    if (!ValueIsEmpty(entry)) return false;
                return true;
            }
            return false;
        }

        internal enum Progress { Dialog, Completed, Failed }

        internal sealed class Invocation
        {
            private readonly GrimoireObjectLink _link;
            private readonly GrimoireObjectSnapshot _snapshot;
            private readonly Function _function;
            private readonly GrimoireObjectSnapshot _definition;
            private readonly bool _hasLink;
            private readonly Func<bool> _cancelled;
            private int _step;
            private int _dialog;
            private bool _entered;
            private bool _appliedWrites;
            private int _callIndex;
            private Invocation _child;
            private Invocation _parent;
            private bool _finished;

            internal Invocation(GrimoireObjectLink link, GrimoireObjectSnapshot snapshot,
                GrimoireObjectSnapshot definition, Function function, Func<bool> cancelled = null)
            {
                _link = link;
                _snapshot = snapshot;
                _definition = definition;
                _hasLink = link != null;
                _function = function;
                _cancelled = cancelled;
            }

            internal Progress Next(out GrimoireDialogAsset dialog, out string start)
            {
                dialog = null;
                start = null;
                if (_hasLink && (!_link || !_link.isActiveAndEnabled ||
                    _link.ActiveSource != GrimoireObjectDataSource.ConnectedSnapshot ||
                    _link.ApiSnapshot?.ObjectId != _snapshot.ObjectId)) return Progress.Failed;
                try
                {
                    if (!string.IsNullOrEmpty(_function.error)) throw new InvalidOperationException(_function.error);
                    var steps = _function.steps ?? Array.Empty<Step>();
                    while (_step < steps.Length)
                    {
                        var step = steps[_step];
                        if (!_entered && !Passes(step))
                        {
                            do { _step++; } while (_step < steps.Length && steps[_step].depth > step.depth);
                            continue;
                        }
                        _entered = true;
                        if (_dialog < (step.dialogs?.Length ?? 0))
                        {
                            var action = step.dialogs[_dialog++];
                            dialog = ResolveDialog(action);
                            start = action.start;
                            return Progress.Dialog;
                        }
                        var sets = step.sets ?? Array.Empty<Expression>();
                        // An unloaded target must not leave an earlier assignment in this step applied.
                        if (!_appliedWrites && _definition.Logic.version >= 2)
                            foreach (var set in sets) ValidateAssignment(set);
                        if (!_appliedWrites) foreach (var set in sets)
                        if (!_appliedWrites)
                        {
                            if (_definition.Logic.version >= 2)
                                foreach (var set in sets) ValidateAssignment(set);
                            foreach (var set in sets)
                            {
                                if (_cancelled?.Invoke() == true) return Progress.Failed;
                                Set(set);
                            }
                            _appliedWrites = true;
                        }
                        while (_callIndex < (step.calls?.Length ?? 0))
                        {
                            if (_cancelled?.Invoke() == true) return Progress.Failed;
                            if (_child == null) _child = BeginCall(step.calls[_callIndex]);
                            if (_child != null)
                            {
                                var progress = _child.Next(out dialog, out start);
                                if (progress != Progress.Completed) return progress;
                                if (_child._link) _child._link.NotifyFunctionCompleted(_child._function.name);
                            }
                            _child = null;
                            _callIndex++;
                        }
                        _appliedWrites = true;
                        while (_callIndex < (step.calls?.Length ?? 0))
                        {
                            if (_cancelled?.Invoke() == true) return Progress.Failed;
                            if (_child == null) _child = BeginCall(step.calls[_callIndex]);
                            if (_child != null)
                            {
                                var progress = _child.Next(out dialog, out start);
                                if (progress != Progress.Completed) return progress;
                                if (_child._link) _child._link.NotifyFunctionCompleted(_child._function.name);
                            }
                            _child = null;
                            _callIndex++;
                        }
                        _step++;
                        _callIndex = 0;
                        _appliedWrites = false;
                        _dialog = 0;
                        _entered = false;
                    }
                }
                catch (InvalidOperationException error)
                {
                    Fail(error.Message);
                    return Progress.Failed;
                }
                if (!_finished && _cancelled?.Invoke() != true)
                {
                    _finished = true;
                    FunctionCompleted?.Invoke(_snapshot, _function.name);
                }
                return Progress.Completed;
            }

            private Invocation BeginCall(GrimoireDialogFunctionCall call)
            {
                if (call == null || string.IsNullOrEmpty(call.objectId) ||
                    !GrimoireDialogObjectResolver.TryFindLogicTarget(_link, call.objectId, out var link, out var target))
                    throw new InvalidOperationException($"Cannot resolve called object '{call?.objectId}'.");
                var function = target.Logic?.FindFunction(call.functionName);
                if (target.Logic?.IsSupported != true || function == null)
                    throw new InvalidOperationException($"Missing public function '{call.functionName}' on '{target.ObjectKey}'.");
                int depth = 0;
                for (var frame = this; frame != null; frame = frame._parent)
                    if (++depth >= 64 || (frame._snapshot.ObjectId == target.ObjectId && frame._function.name == function.name))
                        throw new InvalidOperationException($"Recursive call to '{target.ObjectKey}.{function.name}'.");
                if (link && link.CustomFunctionsOnly)
                {
                    link.NotifyFunctionCompleted(function.name);
                    return null;
                }
                return new Invocation(link, target, target, function, _cancelled) { _parent = this };
            }

            private GrimoireDialogAsset ResolveDialog(Dialog action)
            {
                var id = action.id;
                if (!string.IsNullOrEmpty(action.field))
                {
                    var field = Field(new Operand
                    {
                        kind = string.IsNullOrEmpty(action.objectId) ? "field" : "objectField",
                        objectId = action.objectId, value = action.field
                    }, out _);
                    var ids = field.ReferencedIds();
                    if (ids.Count == 0)
                        throw new InvalidOperationException($"Choose a dialog for '{field.DisplayLabel}' in Grimoire and refresh the Object Link.");
                    id = ids[0];
                }
                var asset = _definition.LogicDialogs?.Find(d => d && (d.DialogId == id || d.DialogKey == id));
                if (!asset) throw new InvalidOperationException($"Dialog '{id}' is unavailable. Refresh the Object Link.");
                if (!string.IsNullOrEmpty(action.start) && asset.FindNode(action.start) == null)
                    throw new InvalidOperationException($"Dialog '{id}' has no start node '{action.start}'.");
                return asset;
            }

            private GrimoireCachedField Field(Operand operand, out GrimoireObjectLink owner)
            {
                owner = _link;
                var snapshot = _snapshot;
                if (operand.kind == "objectField" && operand.objectId != _snapshot.ObjectId && (string.IsNullOrEmpty(operand.objectId) ||
                    !GrimoireDialogObjectResolver.TryFindLogicTarget(_link, operand.objectId, out owner, out snapshot)))
                    throw new InvalidOperationException($"Unavailable target object '{operand.objectId}'. " +
                        "Refresh the calling Object Link from Grimoire and save the scene or prefab. " +
                        "If the target has scene links, check for duplicates.");
                if (snapshot.TryGetField(operand.value, out var field)) return field;
                throw new InvalidOperationException($"Missing field '{operand.value}' on '{snapshot.ObjectId}'.");
            }

            private object Read(Operand operand, bool preserveEmpty = false)
            {
                switch (operand.kind)
                {
                    case "boolean": return bool.Parse(operand.value);
                    case "number": return double.Parse(operand.value, CultureInfo.InvariantCulture);
                    case "string": return operand.value ?? "";
                    case "field":
                    case "objectField":
                        var field = Field(operand, out _);
                        if (!field.IsReferenceField)
                        {
                            // Ordinary numeric comparisons coerce a blank field to zero.
                            if (preserveEmpty && field.Multiple && field.Values.Count > 0) return field.Values;
                            if (preserveEmpty && field.Kind == "number") return field.Value;
                            return GrimoireDialogObjectResolver.ToValue(field);
                        }
                        var ids = field.ReferencedIds();
                        return ids.Count == 1 ? (object)ids[0] : ids;
                    case "variable":
                        if (GrimoireVariables.TryGetElement(operand.value, out _))
                            return GrimoireVariables.GetValue(operand.value);
                        throw new InvalidOperationException($"Missing variable element '{operand.value}'.");
                    default: throw new InvalidOperationException($"Unsupported operand '{operand.kind}'.");
                }
            }

            private void ValidateAssignment(Expression set)
            {
                if (set.op != "equal" && set.op != "add" && set.op != "subtract" && set.op != "append")
                    throw new InvalidOperationException($"Unsupported assignment '{set.op}'.");
                if (set.left.kind == "variable" && set.op == "equal")
                {
                    Read(set.left);
                }
                else
                {
                    if (set.left.kind != "field" && set.left.kind != "objectField")
                        throw new InvalidOperationException("Assignment requires a field.");
                    var field = Field(set.left, out _);
                    if ((set.op == "subtract" || set.op == "append") && !IsObjectList(field))
                        throw new InvalidOperationException($"{set.op} requires an object list on '{field.DisplayLabel}'.");
                }
                ReadAssignmentValue(set);
            }

            private static bool IsObjectList(GrimoireCachedField field) =>
                field.Multiple && (field.FieldType == "glossaryItem" || field.FieldType == "objectList");

            private static bool InvalidReference(string id) =>
                string.IsNullOrWhiteSpace(id) || id.Contains(',') || id.Contains('\r') || id.Contains('\n');

            private bool IsListOperation(Expression set) =>
                set.op == "append" || set.op == "subtract" ||
                (set.op == "add" && (set.left.kind == "field" || set.left.kind == "objectField") &&
                    IsObjectList(Field(set.left, out _)));

            private object ReadAssignmentValue(Expression set)
            {
                if (!IsListOperation(set)) return Read(set.right);

                if (_definition.Logic.version >= 4 && (set.right.kind == "field" || set.right.kind == "objectField"))
                {
                    var source = Field(set.right, out _);
                    if (IsObjectList(source))
                    {
                        // Snapshot the source before writing, including for inventory -= inventory.
                        var ids = source.ReferencedIds();
                        if (ids.Exists(InvalidReference))
                            throw new InvalidOperationException($"Invalid object reference in '{source.DisplayLabel}'.");
                        return ids;
                    }
                    if (source.FieldType != "glossaryItem")
                        throw new InvalidOperationException($"'{source.DisplayLabel}' must contain object references.");
                }

                var value = Read(set.right);
                if (value is string id && !InvalidReference(id)) return new List<string> { id };
                if (set.op == "subtract") return new List<string>();
                throw new InvalidOperationException("Append requires one object reference.");
            }

            private void Set(Expression set)
            {
                var value = ReadAssignmentValue(set);
                if (set.left.kind == "variable" && set.op == "equal")
                {
                    if (!GrimoireVariables.TryGetElement(set.left.value, out _))
                        throw new InvalidOperationException($"Missing variable element '{set.left.value}'.");
                    GrimoireVariables.SetValue(set.left.value, value);
                    return;
                }
                if (set.left.kind != "field" && set.left.kind != "objectField")
                    throw new InvalidOperationException("Assignment requires a field.");
                var field = Field(set.left, out var owner);
                var op = set.op == "add" && IsObjectList(field) ? "append" : set.op;
                switch (op)
                {
                    case "equal": break;
                    case "add": value = AddToField(field, value); break;
                    case "append":
                    case "subtract":
                        var entries = field.ReferencedIds();
                        if (!UpdateReferences(entries, (List<string>)value, op)) return;
                        value = entries;
                        break;
                    default: throw new InvalidOperationException($"Unsupported assignment '{set.op}'.");
                }
                if (!GrimoireDialogObjectResolver.WriteField(owner, field, GrimoireDialogConditions.AsString(value), _function.name))
                    throw new InvalidOperationException($"Unavailable assignment target '{set.left.value}'.");
            }

            private static bool UpdateReferences(List<string> entries, List<string> incoming, string op)
            {
                if (incoming.Count == 0) return false;
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (op == "subtract")
                {
                    foreach (var id in incoming) ids.Add(ObjectIdentity(id));
                    return entries.RemoveAll(entry => ids.Contains(ObjectIdentity(entry))) > 0;
                }

                var previousCount = entries.Count;
                foreach (var entry in entries) ids.Add(ObjectIdentity(entry));
                foreach (var id in incoming)
                    if (ids.Add(ObjectIdentity(id))) entries.Add(id);
                return entries.Count != previousCount;
            }

            private static string ObjectIdentity(string id) =>
                GrimoireObjectCache.TryGet(id, out var item) && !string.IsNullOrEmpty(item.ObjectId)
                    ? item.ObjectId : id;

            private static double AddToField(GrimoireCachedField field, object amount)
            {
                if (field.Kind != "number" || field.Multiple || !GrimoireDialogConditions.IsNumberLike(amount))
                    throw new InvalidOperationException($"Add on '{field.DisplayLabel}' requires a single numeric field and amount.");

                var current = 0d;
                if (!string.IsNullOrEmpty(field.Value) &&
                    !double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out current))
                    throw new InvalidOperationException($"'{field.DisplayLabel}' does not contain a number.");
                var sum = current + GrimoireDialogConditions.ToNumber(amount);
                if (double.IsNaN(sum) || double.IsInfinity(sum))
                    throw new InvalidOperationException($"Add on '{field.DisplayLabel}' exceeds the numeric range.");
                return sum;
            }

            private bool Passes(Step step) => Evaluate(step.conditions, step.joins,
                group => Evaluate(group.terms, group.joins, Compare));

            private static bool Evaluate<T>(T[] items, string[] joins, Func<T, bool> evaluate)
            {
                if (items == null || items.Length == 0) return true;
                var result = evaluate(items[0]);
                for (var i = 1; i < items.Length; i++)
                {
                    var next = evaluate(items[i]);
                    switch (joins[i - 1])
                    {
                        case "and": result &= next; break;
                        case "or": result |= next; break;
                        case "xor": result ^= next; break;
                        default: throw new InvalidOperationException("Unsupported condition join.");
                    }
                }
                return result;
            }

            private bool Compare(Expression term)
            {
                var left = Read(term.left, preserveEmpty: term.IsEmptyCheck);
                if (term.IsEmptyCheck)
                    return term.op == "is_empty" ? ValueIsEmpty(left) : !ValueIsEmpty(left);
                var right = Read(term.right);
                switch (term.op)
                {
                    case "equal": return GrimoireDialogConditions.Compare(left, right, "==");
                    case "not_equal": return GrimoireDialogConditions.Compare(left, right, "!=");
                    case "less_than": return GrimoireDialogConditions.Compare(left, right, "<");
                    case "greater_than": return GrimoireDialogConditions.Compare(left, right, ">");
                    case "less_than_or_equal": return GrimoireDialogConditions.Compare(left, right, "<=");
                    case "greater_than_or_equal": return GrimoireDialogConditions.Compare(left, right, ">=");
                    case "includes":
                    case "not_includes": return GrimoireDialogConditions.Compare(left, right, term.op);
                    default: throw new InvalidOperationException($"Unsupported condition '{term.op}'.");
                }
            }

            internal bool Fail(string detail)
            {
                Debug.LogWarning($"[Grimoire Logic] {(_link ? _link.ObjectKey : _snapshot.ObjectKey)}.{_function.name}: {detail}", _link);
                return false;
            }
        }
    }
}
