using System.Collections.Generic;
using UnityEngine;

namespace Grimoire.PluginV2
{
    /// <summary>The authored, localized data shared by links to one Grimoire object.</summary>
    public sealed class GrimoireObjectAsset : ScriptableObject
    {
        [SerializeField] private string _gameId;
        [SerializeField] private GrimoireObjectSnapshot _snapshot;
        [SerializeField] private List<GrimoireLinkedField> _fields = new List<GrimoireLinkedField>();
        [SerializeField] private List<GrimoireObjectAsset> _references = new List<GrimoireObjectAsset>();

        public string GameId => _gameId;
        public string ObjectId => _snapshot?.ObjectId;
        public string ObjectKey => _snapshot?.ObjectKey;
        public string DisplayName => _snapshot?.Name;
        public string UpdatedAt => _snapshot?.SyncedSourceRevision;
        internal GrimoireObjectSnapshot Snapshot => _snapshot;
        internal IReadOnlyList<GrimoireObjectAsset> References => _references;
        internal static int ImportGeneration { get; private set; }

        internal void SetData(string gameId, GrimoireObjectSnapshot snapshot, List<GrimoireLinkedField> fields)
        {
            _gameId = gameId;
            _snapshot = snapshot;
            _fields = fields;
            ImportGeneration++;
        }

        internal void SetReferences(List<GrimoireObjectAsset> references) => _references = references;

        internal GrimoireObjectSnapshot CopySnapshot() =>
            JsonUtility.FromJson<GrimoireObjectSnapshot>(JsonUtility.ToJson(_snapshot));

        internal List<GrimoireLinkedField> CopyFields(IReadOnlyList<GrimoireLinkedField> previous)
        {
            var overrides = new Dictionary<string, string>(System.StringComparer.Ordinal);
            if (previous != null)
                foreach (var field in previous)
                    if (field != null && field.IsDeviated && !string.IsNullOrEmpty(field.FieldId))
                        overrides[field.FieldId] = field.LocalValue;

            var fields = new List<GrimoireLinkedField>(_fields.Count);
            foreach (var template in _fields)
            {
                var field = template.Copy();
                if (!field.ReadOnly && overrides.TryGetValue(field.FieldId, out var value)) field.LocalValue = value;
                fields.Add(field);
            }
            return fields;
        }
    }
}
