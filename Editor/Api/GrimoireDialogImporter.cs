using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Grimoire.PluginV2.Internal;
using UnityEditor;
using UnityEngine;

namespace Grimoire.PluginV2.Editor
{
    /// <summary>
    /// Downloads a dialog (plus the dialogs it jumps to, its translations, and
    /// speaker names) and bakes it into a <see cref="GrimoireDialogAsset"/>.
    /// Assets live outside Assets/Grimoire because the export importer replaces
    /// that folder.
    /// </summary>
    public static class GrimoireDialogImporter
    {
        public const string AssetsFolder = "Assets/GrimoireDialogs";

        private const int MaxDialogsPerImport = 32;

        public static event Action<GrimoireDialogAsset> Imported;

        /// <summary>Non-fatal remarks from the last import, including unresolved object references.</summary>
        public static List<string> LastImportNotes { get; } = new List<string>();

        /// <summary>Imported dialog assets in the project, keyed by Grimoire dialog id.</summary>
        public static Dictionary<string, GrimoireDialogAsset> FindAllImported()
        {
            var result = new Dictionary<string, GrimoireDialogAsset>(StringComparer.Ordinal);
            foreach (var guid in AssetDatabase.FindAssets("t:" + nameof(GrimoireDialogAsset)))
            {
                var asset = AssetDatabase.LoadAssetAtPath<GrimoireDialogAsset>(AssetDatabase.GUIDToAssetPath(guid));
                if (asset != null && !string.IsNullOrEmpty(asset.DialogId) && !result.ContainsKey(asset.DialogId))
                {
                    result[asset.DialogId] = asset;
                }
            }

            return result;
        }

        public static GrimoireDialogAsset FindImported(string dialogId)
        {
            if (string.IsNullOrEmpty(dialogId))
            {
                return null;
            }

            return FindAllImported().TryGetValue(dialogId, out var asset) ? asset : null;
        }

        /// <summary>
        /// Import (or update) <paramref name="dialogId"/> and every dialog it links to.
        /// Returns the asset for <paramref name="dialogId"/>.
        /// </summary>
        public static Task<ApiResult<GrimoireDialogAsset>> ImportAsync(
            string gameId,
            string dialogId,
            Action<string> progress = null,
            GrimoireTranslationCatalog catalog = null,
            bool syncVariables = true,
            bool saveAssets = true,
            IDictionary<string, DialogResource> resourceCache = null) =>
            ImportAsync(gameId, dialogId, progress, catalog, syncVariables, saveAssets, resourceCache, null);

        internal static async Task<ApiResult<GrimoireDialogAsset>> ImportAsync(
            string gameId, string dialogId, Action<string> progress, GrimoireTranslationCatalog catalog,
            bool syncVariables, bool saveAssets, IDictionary<string, DialogResource> resourceCache,
            Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject> sharedViews,
            HashSet<string> pendingDialogIds = null)
        {
            if (string.IsNullOrEmpty(gameId) || string.IsNullOrEmpty(dialogId))
            {
                return ApiResult<GrimoireDialogAsset>.Fail("Choose a game and a dialog first.");
            }

            var context = GrimoireContentSync.CurrentContext();
            if (!await GrimoireAuthSession.EnsureFreshTokenAsync())
            {
                return ApiResult<GrimoireDialogAsset>.Fail("Your Grimoire session has expired. Sign in again.");
            }

            LastImportNotes.Clear();
            var fetched = new Dictionary<string, DialogResource>(StringComparer.Ordinal);
            var nodesById = new Dictionary<string, List<DialogNodeDto>>(StringComparer.Ordinal);
            var startById = new Dictionary<string, string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            var queued = new HashSet<string>(StringComparer.Ordinal) { dialogId };
            queue.Enqueue(dialogId);
            sharedViews = sharedViews ?? new Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject>(StringComparer.Ordinal);
            var calls = new GrimoireDialogCallDependencies(sharedViews,
                (id, logic) => GrimoireLocalizedObjectLoader.LoadAsync(gameId, id, catalog, progress,
                    includeLogic: logic, bindLogicDialogs: false));

            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                progress?.Invoke(fetched.Count == 0 ? "Downloading dialog..." : $"Downloading linked dialog {fetched.Count}...");

                ApiResult<DialogResource> result;
                if (resourceCache != null && resourceCache.TryGetValue(id, out var cached))
                {
                    result = ApiResult<DialogResource>.Ok(cached);
                }
                else
                {
                    result = await GrimoireApiClient.GetDialogAsync(gameId, id);
                    if (result.Success && result.Data != null && resourceCache != null)
                    {
                        resourceCache[id] = result.Data;
                    }
                }
                if (!result.Success)
                {
                    if (id == dialogId)
                    {
                        var detail = result.HttpStatus > 0 ? $"{result.Error} (HTTP {result.HttpStatus})" : result.Error;
                        return ApiResult<GrimoireDialogAsset>.Fail(detail, result.Code, result.HttpStatus);
                    }

                    Debug.LogWarning($"[Grimoire Dialog] Could not download linked dialog '{id}': {result.Error}");
                    LastImportNotes.Add(
                        $"Linked dialog '{id}' was not updated ({result.Error}).");
                    continue;
                }

                fetched[id] = result.Data;
                nodesById[id] = NormalizeNodes(result.Data.data, out var start);
                startById[id] = start;

                var children = await calls.DiscoverAsync(id, nodesById[id]);
                if (!children.Success)
                    return ApiResult<GrimoireDialogAsset>.Fail($"Function call in '{id}': {children.Error}", children.Code, children.HttpStatus);
                foreach (var child in children.Data)
                    if (queued.Add(child)) queue.Enqueue(child);

                foreach (var linkedId in CollectLinkedDialogIds(nodesById[id]))
                {
                    if (pendingDialogIds != null && !pendingDialogIds.Contains(linkedId)) continue;
                    if (pendingDialogIds == null && queued.Count >= MaxDialogsPerImport)
                    {
                        break;
                    }

                    if (queued.Add(linkedId))
                    {
                        queue.Enqueue(linkedId);
                    }
                }
            }

            if (catalog == null)
            {
                var catalogResult = await GrimoireTranslationCatalog.LoadAsync(gameId, progress);
                if (catalogResult.Success)
                {
                    catalog = catalogResult.Data;
                }
                else
                {
                    LastImportNotes.Add(
                        $"Translations could not be downloaded; source text was kept ({catalogResult.Error}).");
                }
            }

            var strings = ToStringMap(catalog);

            if (syncVariables)
            {
                var variables = await GrimoireVariableSync.SyncAsync(
                    gameId, progress, catalog, saveAssets);
                if (!variables.Success)
                {
                    LastImportNotes.Add(
                        $"Variables were not synced ({variables.Error}). Type values such as moods show as ids until they are.");
                }
            }

            if (fetched.Values.Any(d => d.data?.speakerMode == "object"))
            {
                progress?.Invoke("Resolving speakers...");
                await GrimoireObjectKeyResolver.EnsureLibraryCachedAsync(gameId);
            }

            var builtNodes = new Dictionary<string, List<GrimoireDialogNode>>(StringComparer.Ordinal);
            foreach (var pair in fetched)
            {
                builtNodes[pair.Key] = BuildNodes(nodesById[pair.Key], pair.Value.data?.speakerMode, gameId, strings);
            }

            await ResolveObjectFieldsAsync(
                gameId,
                builtNodes.Values.SelectMany(n => n),
                progress,
                catalog, sharedViews: sharedViews);

            progress?.Invoke("Writing assets...");
            if (GrimoireContentSync.CurrentContext() != context || GrimoireContentSync.ItemPullInterrupted)
                return ApiResult<GrimoireDialogAsset>.Fail("The workspace or editor mode changed during import.");
            var existing = FindAllImported();
            if (pendingDialogIds != null)
            {
                foreach (var linkedId in nodesById.Values.SelectMany(CollectLinkedDialogIds))
                    if (!fetched.ContainsKey(linkedId) &&
                        (!existing.TryGetValue(linkedId, out var linked) || linked.GameId != gameId))
                        return ApiResult<GrimoireDialogAsset>.Fail(
                            $"Linked dialog '{linkedId}' is missing. Include it in the update list and sync again.");
            }

            EnsureFolder();
            var assets = new Dictionary<string, GrimoireDialogAsset>(StringComparer.Ordinal);
            var added = new List<GrimoireDialogAsset>();
            foreach (var pair in fetched)
            {
                var resource = pair.Value;
                if (!existing.TryGetValue(pair.Key, out var asset))
                {
                    asset = ScriptableObject.CreateInstance<GrimoireDialogAsset>();
                    var path = AssetDatabase.GenerateUniqueAssetPath($"{AssetsFolder}/{FileNameFor(resource)}.asset");
                    AssetDatabase.CreateAsset(asset, path);
                    existing[pair.Key] = asset;
                    added.Add(asset);
                }

                var data = resource.data ?? new DialogDataDto();
                asset.SetImportedData(
                    resource.id,
                    resource.dialog_key,
                    resource.name,
                    resource.description,
                    gameId,
                    resource.updated_at,
                    data.speakerMode,
                    startById[pair.Key],
                    BuildVariables(data.variables),
                    builtNodes[pair.Key],
                    catalog?.SourceLanguage);
                assets[pair.Key] = asset;
            }

            calls.Bind(gameId, assets, existing);
            foreach (var pair in assets)
            {
                var linked = new List<GrimoireDialogAsset>();
                foreach (var linkedId in CollectLinkedDialogIds(nodesById[pair.Key]))
                {
                    if (existing.TryGetValue(linkedId, out var target) && target != pair.Value && !linked.Contains(target))
                    {
                        linked.Add(target);
                    }
                }

                pair.Value.SetLinkedDialogs(linked);
                EditorUtility.SetDirty(pair.Value);
            }

            if (added.Count > 0)
            {
                foreach (var asset in existing.Values)
                {
                    if (asset.GameId != gameId || assets.ContainsKey(asset.DialogId) ||
                        !GrimoireDialogCallDependencies.AddDialogFieldChoices(asset, added)) continue;
                    EditorUtility.SetDirty(asset);
                    if (saveAssets) AssetDatabase.SaveAssetIfDirty(asset);
                }
            }

            if (saveAssets)
            {
                foreach (var asset in assets.Values) AssetDatabase.SaveAssetIfDirty(asset);
            }

            var root = assets[dialogId];
            pendingDialogIds?.ExceptWith(assets.Keys);
            Imported?.Invoke(root);
            return ApiResult<GrimoireDialogAsset>.Ok(root);
        }

        // -----------------------------------------------------------------
        // Graph normalization
        // -----------------------------------------------------------------

        /// <summary>
        /// The node list for a dialog. Legacy section dialogs are flattened: each
        /// field becomes a node, chained to the next field and then the next section.
        /// </summary>
        internal static List<DialogNodeDto> NormalizeNodes(DialogDataDto data, out string startingNode)
        {
            startingNode = null;
            if (data == null)
            {
                return new List<DialogNodeDto>();
            }

            if (data.nodes != null && data.nodes.Length > 0)
            {
                var nodes = data.nodes.Where(n => n != null).ToList();
                foreach (var node in nodes)
                {
                    node.node_identifier = FirstNonEmpty(node.node_identifier, node.id);
                }

                OverlaySectionFields(data, nodes);
                startingNode = FirstNonEmpty(data.startingNode, data.startingSection, nodes.FirstOrDefault()?.node_identifier);
                return nodes;
            }

            var sections = (data.sections ?? Array.Empty<DialogSectionDto>())
                .Where(s => s != null)
                .OrderBy(s => s.order_index ?? 0)
                .ToList();

            var result = new List<DialogNodeDto>();
            var firstIdentifiers = sections.Select(s => FirstNonEmpty(s.section_identifier, s.id)).ToList();

            for (var si = 0; si < sections.Count; si++)
            {
                var fields = OrderedFields(sections[si]);
                for (var fi = 0; fi < fields.Count; fi++)
                {
                    var field = fields[fi];
                    field.node_identifier = fi == 0 ? firstIdentifiers[si] : $"{firstIdentifiers[si]}__{fi + 1}";
                    if (string.IsNullOrEmpty(field.name))
                    {
                        field.name = sections[si].name;
                    }

                    var hasExplicitLink = !string.IsNullOrEmpty(FirstNonEmpty(field.next_node, field.next_section, field.next_dialog));
                    var flowsOn = field.type != "question" && field.type != "condition" &&
                                  field.type != "end-dialog" && field.type != "end-text";
                    if (!hasExplicitLink && flowsOn)
                    {
                        if (fi < fields.Count - 1)
                        {
                            field.next_node = $"{firstIdentifiers[si]}__{fi + 2}";
                        }
                        else if (si < sections.Count - 1)
                        {
                            field.next_node = firstIdentifiers[si + 1];
                        }
                    }

                    result.Add(field);
                }
            }

            startingNode = FirstNonEmpty(data.startingSection, data.startingNode, firstIdentifiers.FirstOrDefault());
            return result;
        }

        /// <summary>
        /// Nodes are the saved source of truth, but the flow editor writes branch
        /// targets onto the section copy (next_section / next_field) and an older
        /// node copy can be missing them. Copy those across so a variable branch
        /// still has somewhere to go.
        /// </summary>
        private static void OverlaySectionFields(DialogDataDto data, List<DialogNodeDto> nodes)
        {
            if (data.sections == null)
            {
                return;
            }

            var fieldsById = new Dictionary<string, DialogNodeDto>(StringComparer.Ordinal);
            foreach (var section in data.sections)
            {
                if (section?.fields == null)
                {
                    continue;
                }

                foreach (var field in section.fields)
                {
                    if (field != null && !string.IsNullOrEmpty(field.id) && !fieldsById.ContainsKey(field.id))
                    {
                        fieldsById[field.id] = field;
                    }
                }
            }

            foreach (var node in nodes)
            {
                if (node == null || string.IsNullOrEmpty(node.id) || !fieldsById.TryGetValue(node.id, out var field))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(node.type))
                {
                    node.type = field.type;
                }

                if (node.functionCall == null) node.functionCall = field.functionCall;

                if (node.condition == null)
                {
                    node.condition = field.condition;
                }

                if (string.IsNullOrEmpty(FirstNonEmpty(node.next_node, node.next_section, node.next_field, node.next_dialog)))
                {
                    node.next_node = field.next_node;
                    node.next_section = field.next_section;
                    node.next_field = field.next_field;
                    node.next_dialog = field.next_dialog;
                    node.next_dialog_node = FirstNonEmpty(node.next_dialog_node, field.next_dialog_node);
                    node.next_dialog_section = FirstNonEmpty(node.next_dialog_section, field.next_dialog_section);
                }
                else if (string.IsNullOrEmpty(node.next_field))
                {
                    node.next_field = field.next_field;
                }

                if ((node.conditionOptions == null || node.conditionOptions.Length == 0) &&
                    field.conditionOptions != null && field.conditionOptions.Length > 0)
                {
                    node.conditionOptions = field.conditionOptions;
                    continue;
                }

                if (node.conditionOptions == null || field.conditionOptions == null)
                {
                    continue;
                }

                for (var i = 0; i < node.conditionOptions.Length && i < field.conditionOptions.Length; i++)
                {
                    var target = node.conditionOptions[i];
                    var source = field.conditionOptions[i];
                    if (target == null || source == null)
                    {
                        continue;
                    }

                    if (string.IsNullOrEmpty(FirstNonEmpty(target.next_node, target.next_section, target.next_field, target.next_dialog)))
                    {
                        target.next_node = source.next_node;
                        target.next_section = source.next_section;
                        target.next_field = source.next_field;
                        target.next_dialog = source.next_dialog;
                        target.next_dialog_node = source.next_dialog_node;
                        target.next_dialog_section = source.next_dialog_section;
                    }
                    else if (string.IsNullOrEmpty(target.next_field))
                    {
                        target.next_field = source.next_field;
                    }

                    if (string.IsNullOrEmpty(target.next_section))
                    {
                        target.next_section = source.next_section;
                    }
                }
            }
        }

        private static List<DialogNodeDto> OrderedFields(DialogSectionDto section)
        {
            var fields = (section.fields ?? Array.Empty<DialogNodeDto>()).Where(f => f != null).ToList();
            if (section.fieldOrder == null || section.fieldOrder.Length == 0)
            {
                return fields.OrderBy(f => f.order_index ?? 0).ToList();
            }

            var ordered = new List<DialogNodeDto>();
            foreach (var id in section.fieldOrder)
            {
                var match = fields.FirstOrDefault(f => f.id == id);
                if (match != null && !ordered.Contains(match))
                {
                    ordered.Add(match);
                }
            }

            ordered.AddRange(fields.Where(f => !ordered.Contains(f)).OrderBy(f => f.order_index ?? 0));
            return ordered;
        }

        private static IEnumerable<string> CollectLinkedDialogIds(List<DialogNodeDto> nodes)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in nodes)
            {
                var candidates = new List<string> { node.next_dialog, node.next_dialog_true, node.next_dialog_false };
                if (node.options != null)
                {
                    candidates.AddRange(node.options.Where(o => o != null).Select(o => o.next_dialog));
                }

                if (node.conditionOptions != null)
                {
                    candidates.AddRange(node.conditionOptions.Where(o => o != null).Select(o => o.next_dialog));
                }

                foreach (var id in candidates)
                {
                    if (!string.IsNullOrEmpty(id) && seen.Add(id))
                    {
                        yield return id;
                    }
                }
            }
        }

        // -----------------------------------------------------------------
        // DTO -> runtime data
        // -----------------------------------------------------------------

        internal static List<GrimoireDialogNode> BuildNodes(
            List<DialogNodeDto> source,
            string speakerMode,
            string gameId,
            Dictionary<string, StringResource> strings)
        {
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dto in source)
            {
                if (!string.IsNullOrEmpty(dto.node_identifier))
                {
                    known.Add(dto.node_identifier);
                }

                if (!string.IsNullOrEmpty(dto.id))
                {
                    known.Add(dto.id);
                }
            }

            var nodes = new List<GrimoireDialogNode>(source.Count);
            foreach (var dto in source)
            {
                var str = FindString(strings, dto.string_id);
                var node = new GrimoireDialogNode
                {
                    id = dto.id ?? "",
                    identifier = dto.node_identifier ?? "",
                    name = dto.name ?? "",
                    type = MapType(dto.type),
                    functionCall = dto.functionCall,
                    text = FirstNonEmpty(dto.text, str?.source_text) ?? "",
                    stringId = dto.string_id ?? "",
                    voiceUrl = str?.voice_url ?? "",
                    translations = ToTranslations(str),
                    speakerId = dto.speaker ?? "",
                    speakerName = SpeakerName(dto.speaker, speakerMode, gameId),
                    next = ToNavigationLink(known, dto.next_node, dto.next_section, dto.next_field, dto.next_dialog,
                        dto.next_dialog_node, dto.next_dialog_section),
                    pickOnce = dto.pickOnce ?? false,
                    conditionVariable = dto.condition?.variable ?? "",
                    conditionCheckVariable = dto.condition?.checkVariable ?? "",
                    conditionSubjectRef = ToRef(dto.condition?.subjectRef),
                    conditionCheckRef = ToRef(dto.condition?.checkRef),
                    whenTrue = ToLink(dto.next_section_true, dto.next_dialog_true, dto.next_dialog_section_true),
                    whenFalse = ToLink(dto.next_section_false, dto.next_dialog_false, dto.next_dialog_section_false),
                    setter = ToAction(dto.setter),
                };

                if (dto.options != null)
                {
                    foreach (var option in dto.options.Where(o => o != null).OrderBy(o => o.order_index ?? 0))
                    {
                        var optionString = FindString(strings, option.string_id);
                        node.options.Add(new GrimoireDialogOption
                        {
                            id = option.id ?? "",
                            text = FirstNonEmpty(option.option_text, optionString?.source_text) ?? "",
                            stringId = option.string_id ?? "",
                            translations = ToTranslations(optionString),
                            link = ToNavigationLink(known, option.next_node, option.next_section, option.next_field,
                                option.next_dialog, option.next_dialog_node, option.next_dialog_section),
                            action = ToAction(option.variableAction),
                            visibleWhen = ToCondition(option.visibilityCondition),
                            alwaysAvailable = option.alwaysAvailable ?? false,
                        });
                    }
                }

                if (dto.conditionOptions != null)
                {
                    foreach (var branch in dto.conditionOptions.Where(o => o != null))
                    {
                        node.conditionBranches.Add(new GrimoireDialogConditionBranch
                        {
                            op = string.IsNullOrEmpty(branch.@operator) ? "==" : branch.@operator,
                            value = GrimoireDialogValue.From(branch.condition_value),
                            valueRef = ToRef(branch.valueRef),
                            link = ToNavigationLink(known, branch.next_node, branch.next_section, branch.next_field,
                                branch.next_dialog, branch.next_dialog_node, branch.next_dialog_section),
                        });
                    }
                }

                CollectTextRefs(node);
                nodes.Add(node);
            }

            return nodes;
        }

        private static void CollectTextRefs(GrimoireDialogNode node)
        {
            GrimoireDialogTextTokens.Collect(node.text, node.textRefs);
            foreach (var translation in node.translations)
            {
                GrimoireDialogTextTokens.Collect(translation?.text, node.textRefs);
            }

            foreach (var option in node.options)
            {
                GrimoireDialogTextTokens.Collect(option?.text, node.textRefs);
                if (option?.translations == null)
                {
                    continue;
                }

                foreach (var translation in option.translations)
                {
                    GrimoireDialogTextTokens.Collect(translation?.text, node.textRefs);
                }
            }
        }

        private static List<GrimoireDialogVariable> BuildVariables(DialogVariableDto[] source)
        {
            var variables = new List<GrimoireDialogVariable>();
            if (source == null)
            {
                return variables;
            }

            foreach (var dto in source)
            {
                if (dto == null || string.IsNullOrEmpty(dto.name))
                {
                    continue;
                }

                variables.Add(new GrimoireDialogVariable
                {
                    name = dto.name,
                    type = string.IsNullOrEmpty(dto.type) ? "text" : dto.type,
                    initialValue = GrimoireDialogValue.From(dto.initialValue),
                    description = dto.description ?? "",
                    hasRange = dto.rangeMin.HasValue && dto.rangeMax.HasValue,
                    rangeMin = dto.rangeMin ?? 0d,
                    rangeMax = dto.rangeMax ?? 0d,
                });
            }

            return variables;
        }

        private static GrimoireDialogNodeType MapType(string type)
        {
            switch ((type ?? "").Trim().ToLowerInvariant())
            {
                case "question": return GrimoireDialogNodeType.Question;
                case "context": return GrimoireDialogNodeType.Context;
                case "condition":
                case "variable-branch":
                case "variable_branch":
                    return GrimoireDialogNodeType.Condition;
                case "function-call": return GrimoireDialogNodeType.FunctionCall;
                case "setter": return GrimoireDialogNodeType.Setter;
                case "jump": return GrimoireDialogNodeType.Jump;
                case "external-dialog": return GrimoireDialogNodeType.ExternalDialog;
                case "end-dialog":
                case "end-text":
                    return GrimoireDialogNodeType.End;
                default:
                    return GrimoireDialogNodeType.Line;
            }
        }

        /// <summary>
        /// The flow editor stores a branch target as next_section (what the play
        /// view follows) plus next_field (the exact node id). next_node is often
        /// a stale copy. Pick the first candidate that names a node in this dialog.
        /// </summary>
        private static GrimoireDialogLink ToNavigationLink(
            HashSet<string> known,
            string nextNode,
            string nextSection,
            string nextField,
            string nextDialog,
            string nextDialogNode,
            string nextDialogSection)
        {
            if (!string.IsNullOrWhiteSpace(nextDialog))
            {
                return ToLink("", nextDialog, FirstNonEmpty(nextDialogNode, nextDialogSection));
            }

            return ToLink(ChooseLocalTarget(known, nextSection, nextNode, nextField), "", "");
        }

        private static string ChooseLocalTarget(HashSet<string> known, params string[] candidates)
        {
            string fallback = null;
            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                var trimmed = candidate.Trim();
                if (fallback == null)
                {
                    fallback = trimmed;
                }

                if (known != null && known.Contains(trimmed))
                {
                    return trimmed;
                }
            }

            return fallback;
        }

        private static GrimoireDialogLink ToLink(string nextNode, string nextDialog, string nextDialogNode)
        {
            return new GrimoireDialogLink
            {
                nextNode = nextNode ?? "",
                nextDialogId = nextDialog ?? "",
                nextDialogNode = nextDialogNode ?? "",
            };
        }

        private static GrimoireDialogValueRef ToRef(ValueRefDto dto)
        {
            if (dto == null || string.IsNullOrEmpty(dto.source))
            {
                return new GrimoireDialogValueRef();
            }

            return new GrimoireDialogValueRef
            {
                source = dto.source,
                literal = GrimoireDialogValue.From(dto.value),
                variableName = dto.variableName ?? "",
                typeId = dto.typeId ?? "",
                elementId = dto.elementId ?? "",
                objectId = dto.objectId ?? "",
                sectionId = dto.sectionId ?? "",
                fieldId = dto.fieldId ?? "",
                label = dto.label ?? "",
            };
        }

        private static GrimoireDialogVariableAction ToAction(VariableActionDto dto)
        {
            if (dto == null)
            {
                return new GrimoireDialogVariableAction();
            }

            return new GrimoireDialogVariableAction
            {
                variable = dto.variable ?? "",
                op = string.IsNullOrEmpty(dto.@operator) ? "set" : dto.@operator,
                value = GrimoireDialogValue.From(dto.value),
                targetRef = ToRef(dto.targetRef),
                valueRef = ToRef(dto.valueRef),
                enforceRange = dto.enforceRange ?? true,
            };
        }

        private static GrimoireDialogCondition ToCondition(VariableConditionDto dto)
        {
            if (dto == null)
            {
                return new GrimoireDialogCondition();
            }

            return new GrimoireDialogCondition
            {
                variable = dto.variable ?? "",
                op = string.IsNullOrEmpty(dto.@operator) ? "==" : dto.@operator,
                value = GrimoireDialogValue.From(dto.value),
                subjectRef = ToRef(dto.subjectRef),
                valueRef = ToRef(dto.valueRef),
            };
        }

        // -----------------------------------------------------------------
        // Object field references
        // -----------------------------------------------------------------

        /// <summary>
        /// The dialog API references object fields by UUID, but the export's
        /// ObjectRuntime is keyed by object code id and field name. Bake both in.
        /// </summary>
        internal static async Task ResolveObjectFieldsAsync(
            string gameId,
            IEnumerable<GrimoireDialogNode> nodes,
            Action<string> progress,
            GrimoireTranslationCatalog catalog,
            Func<string, Task<ApiResult<GrimoireLocalizedObjectLoader.LoadedObject>>> objectLoader = null,
            Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject> sharedViews = null)
        {
            var nodeList = nodes.ToList();
            var refs = nodeList.SelectMany(AllRefs)
                .Where(r => r != null && r.source == GrimoireDialogValueRef.SourceObjectField && !string.IsNullOrEmpty(r.objectId))
                .ToList();
            var textRefs = new HashSet<GrimoireDialogValueRef>(nodeList.SelectMany(n => n.textRefs));
            var collectionRefs = new HashSet<GrimoireDialogValueRef>(nodeList.Select(n => n.CollectionSubject));
            if (refs.Count == 0)
            {
                return;
            }

            progress?.Invoke("Resolving object fields...");
            if (objectLoader == null)
            {
                await GrimoireObjectKeyResolver.EnsureLibraryCachedAsync(gameId);
                objectLoader = id => GrimoireLocalizedObjectLoader.LoadAsync(gameId, id, catalog, progress);
            }

            var views = new Dictionary<string, GrimoireLocalizedObjectLoader.LoadedObject>(StringComparer.Ordinal);
            var withoutKey = new HashSet<string>(StringComparer.Ordinal);
            foreach (var reference in refs)
            {
                if (!views.TryGetValue(reference.objectId, out var loaded) &&
                    !(sharedViews != null && sharedViews.TryGetValue(reference.objectId, out loaded)))
                {
                    var result = await objectLoader(reference.objectId);
                    loaded = result.Success ? result.Data : null;
                    views[reference.objectId] = loaded;
                    if (loaded != null && sharedViews != null) sharedViews[reference.objectId] = loaded;
                    if (!result.Success)
                    {
                        var detail = result.Error ?? "Unknown error";
                        if (!string.IsNullOrEmpty(result.Code)) detail += $" [{result.Code}]";
                        if (result.HttpStatus > 0) detail += $" (HTTP {result.HttpStatus})";
                        var note = $"Could not load object '{reference.label}' ({reference.objectId}) " +
                                   $"for game '{gameId}': {detail}.";
                        if (result.Code == "resource_not_accessible")
                            note += " Check that the dialog references an object in the selected game; " +
                                    "re-select the object field in Grimoire if the dialog was copied from another game.";
                        else if (result.Code == "not_found")
                            note += " Re-select the object field in Grimoire; the referenced object may have been deleted or replaced.";
                        LastImportNotes.Add(note);
                        Debug.LogWarning("[Grimoire Dialog] " + note);
                    }
                }

                var view = loaded?.Source;
                GrimoireObjectKeyResolver.TryGetSummary(gameId, reference.objectId, null, out var summary);
                reference.objectKey = FirstNonEmpty(summary?.code_id, view?.@object?.code_id) ?? "";
                reference.objectName = FirstNonEmpty(summary?.name, view?.@object?.name, LabelObjectPart(reference.label)) ?? "";

                var field = view?.sections?
                    .Where(s => s?.fields != null)
                    .SelectMany(s => s.fields)
                    .FirstOrDefault(f => f != null && f.id == reference.fieldId);
                reference.fieldName = FirstNonEmpty(field?.label, LabelFieldPart(reference.label)) ?? "";
                reference.fieldType = field?.kind ?? "";
                if (collectionRefs.Contains(reference))
                {
                    reference.authoredEntries = loaded?.Snapshot?.CollectionEntries(reference.fieldId);
                    reference.hasAuthoredCollection = reference.authoredEntries != null;
                }
                var authored = textRefs.Contains(reference)
                    ? ReadAuthoredDisplayText(field) ?? (field == null ? NullIfEmpty(reference.objectName) : null)
                    : ReadAuthoredFieldValue(field);
                if (authored != null)
                {
                    reference.authoredValue = GrimoireDialogValue.From(authored);
                }

                if (textRefs.Contains(reference) && loaded?.Snapshot != null &&
                    loaded.Snapshot.TryGetField(reference.fieldId, out var cached))
                {
                    reference.localizedAuthoredText.Clear();
                    foreach (var language in catalog?.Languages ?? Array.Empty<string>())
                    {
                        if (string.IsNullOrEmpty(language) ||
                            string.Equals(language, catalog.SourceLanguage, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var localizedText = LocalizedDisplayText(cached, language);
                        if (!string.IsNullOrEmpty(localizedText))
                        {
                            reference.localizedAuthoredText.Add(
                                new GrimoireLocalizedText(language, localizedText));
                        }
                    }
                }

                // A failed download leaves the key unknown; it does not prove the object has no Code ID.
                if (view?.@object != null && string.IsNullOrEmpty(reference.objectKey) && withoutKey.Add(reference.objectId))
                {
                    var shown = string.IsNullOrEmpty(reference.objectName) ? reference.objectId : reference.objectName;
                    LastImportNotes.Add(
                        $"'{shown}' has no Code ID in Grimoire. The dialog can only match it to an Object Link by UUID; " +
                        "give the object a Code ID in Grimoire so the link stays stable.");
                }
            }
        }

        private static string LocalizedDisplayText(
            GrimoireCachedField field,
            string languageCode)
        {
            if (field == null)
            {
                return "";
            }

            if (field.IsVariableField)
            {
                var names = new List<string>();
                foreach (var id in field.ReferencedIds())
                {
                    names.Add(GrimoireVariables.TryGetElement(id, out var element)
                        ? element.GetDisplayName(languageCode)
                        : id);
                }

                return string.Join(", ", names);
            }

            if (field.IsReference)
            {
                return string.Join(
                    ", ",
                    field.References.Where(r => r != null)
                        .Select(r => r.GetDisplayName(languageCode)));
            }

            var values = field.GetDisplayValues(languageCode);
            return field.Multiple && values.Count > 1
                ? string.Join(", ", values)
                : field.GetDisplayValue(languageCode);
        }

        // Dialog editor labels look like "Hendrik: has beard".
        private static string LabelObjectPart(string label)
        {
            if (string.IsNullOrEmpty(label))
            {
                return null;
            }

            var colon = label.LastIndexOf(':');
            return colon > 0 ? label.Substring(0, colon).Trim() : null;
        }

        /// <summary>Library value a variable branch can use before ObjectRuntime is written.</summary>
        private static object ReadAuthoredFieldValue(ViewField field)
        {
            if (field?.values == null || field.values.Length == 0)
            {
                return null;
            }

            if (field.multiple)
            {
                var parts = new List<string>();
                foreach (var value in field.values)
                {
                    var piece = ReadAuthoredValue(field.kind, value);
                    if (piece != null)
                    {
                        parts.Add(Convert.ToString(piece, System.Globalization.CultureInfo.InvariantCulture) ?? "");
                    }
                }

                return parts.Count == 0 ? null : string.Join(",", parts);
            }

            return ReadAuthoredValue(field.kind, field.values[0]);
        }

        /// <summary>Library value as the player reads it in a text: reference names, values joined with ", ".</summary>
        private static string ReadAuthoredDisplayText(ViewField field)
        {
            if (field?.values == null || field.values.Length == 0)
            {
                return NullIfEmpty(field?.plain);
            }

            var parts = new List<string>();
            foreach (var value in field.values)
            {
                var piece = value?.reference != null
                    ? FirstNonEmpty(value.reference.name, value.reference.code_id, value.reference.id)
                    : Convert.ToString(ReadAuthoredValue(field.kind, value), System.Globalization.CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(piece))
                {
                    parts.Add(piece);
                }
            }

            return parts.Count == 0 ? NullIfEmpty(field.plain) : string.Join(", ", parts);
        }

        private static string NullIfEmpty(string value)
        {
            return string.IsNullOrEmpty(value) ? null : value;
        }

        private static object ReadAuthoredValue(string kind, ViewValue value)
        {
            if (value == null)
            {
                return null;
            }

            if (kind == ObjectViewKinds.Boolean && value.boolean != null)
            {
                return value.boolean.value;
            }

            if (kind == ObjectViewKinds.Number && value.number != null)
            {
                return value.number.integer
                    ? (object)(long)Math.Round(value.number.value)
                    : value.number.value;
            }

            if (value.reference != null && !string.IsNullOrEmpty(value.reference.id))
            {
                return value.reference.id;
            }

            if (!string.IsNullOrEmpty(value.text?.content))
            {
                return value.text.content;
            }

            return string.IsNullOrEmpty(value.plain) ? null : value.plain;
        }

        private static IEnumerable<GrimoireDialogValueRef> AllRefs(GrimoireDialogNode node)
        {
            yield return node.conditionSubjectRef;
            yield return node.conditionCheckRef;
            yield return node.setter?.targetRef;
            yield return node.setter?.valueRef;

            foreach (var branch in node.conditionBranches)
            {
                yield return branch?.valueRef;
            }

            foreach (var option in node.options)
            {
                yield return option?.action?.targetRef;
                yield return option?.action?.valueRef;
                yield return option?.visibleWhen?.subjectRef;
                yield return option?.visibleWhen?.valueRef;
            }

            foreach (var textRef in node.textRefs)
            {
                yield return textRef;
            }
        }

        // Dialog editor labels look like "bed: interactionCount".
        private static string LabelFieldPart(string label)
        {
            if (string.IsNullOrEmpty(label))
            {
                return null;
            }

            var colon = label.LastIndexOf(':');
            return colon >= 0 ? label.Substring(colon + 1).Trim() : null;
        }

        // -----------------------------------------------------------------
        // Strings and speakers
        // -----------------------------------------------------------------

        private static Dictionary<string, StringResource> ToStringMap(
            GrimoireTranslationCatalog catalog)
        {
            var map = new Dictionary<string, StringResource>(StringComparer.Ordinal);
            if (catalog == null)
            {
                return map;
            }

            foreach (var str in catalog.Strings)
            {
                if (str != null && !string.IsNullOrEmpty(str.id))
                {
                    map[str.id] = str;
                }
            }

            return map;
        }

        private static StringResource FindString(Dictionary<string, StringResource> strings, string stringId)
        {
            return !string.IsNullOrEmpty(stringId) && strings.TryGetValue(stringId, out var str) ? str : null;
        }

        private static List<GrimoireDialogTranslation> ToTranslations(StringResource str)
        {
            var rows = new List<GrimoireDialogTranslation>();
            if (str?.translations == null)
            {
                return rows;
            }

            foreach (var translation in str.translations)
            {
                if (translation == null || string.IsNullOrEmpty(translation.language_code))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(translation.translated_text) && string.IsNullOrEmpty(translation.voice_url))
                {
                    continue;
                }

                rows.Add(new GrimoireDialogTranslation
                {
                    languageCode = translation.language_code,
                    text = translation.translated_text ?? "",
                    voiceUrl = translation.voice_url ?? "",
                });
            }

            return rows;
        }

        // Speaker type elements have no Public API endpoint yet, so "type" mode
        // keeps only the raw id in speakerId.
        private static string SpeakerName(string speaker, string speakerMode, string gameId)
        {
            if (string.IsNullOrEmpty(speaker))
            {
                return "";
            }

            switch (speakerMode)
            {
                case "free-text":
                    return speaker;
                case "object":
                    return GrimoireObjectKeyResolver.TryGetSummary(gameId, speaker, speaker, out var summary) &&
                           !string.IsNullOrEmpty(summary?.name)
                        ? summary.name
                        : "";
                default:
                    return "";
            }
        }

        // -----------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------

        private static void EnsureFolder()
        {
            if (!AssetDatabase.IsValidFolder(AssetsFolder))
            {
                AssetDatabase.CreateFolder("Assets", AssetsFolder.Substring("Assets/".Length));
            }
        }

        private static string FileNameFor(DialogResource resource)
        {
            var raw = FirstNonEmpty(resource.dialog_key, resource.name, resource.id) ?? "Dialog";
            var clean = Regex.Replace(raw, @"[^A-Za-z0-9_\- ]+", "_").Trim();
            return string.IsNullOrEmpty(clean) ? "Dialog" : clean;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }

            return null;
        }
    }
}
