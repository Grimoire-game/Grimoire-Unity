using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace Grimoire.PluginV2
{
    /// <summary>Reads multi-value fields for the C# types generated from API templates.</summary>
    public static class GrimoireTemplateLists
    {
        public static IReadOnlyList<string> StringValues(GrimoireObjectLink link, string fieldId)
        {
            var snapshot = link.Snapshot;
            return snapshot != null && snapshot.TryGetField(fieldId, out var field)
                ? (IReadOnlyList<string>)field.Values : Array.Empty<string>();
        }

        public static IReadOnlyList<double> NumberValues(GrimoireObjectLink link, string fieldId) =>
            ConvertValues(link, fieldId, value => double.TryParse(value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var number) ? number : 0d);

        public static IReadOnlyList<bool> BoolValues(GrimoireObjectLink link, string fieldId) =>
            ConvertValues(link, fieldId, value => GrimoireObjectSnapshot.TryParseBool(value, out var flag) && flag);

        public static IReadOnlyList<Vector2> Vector2Values(GrimoireObjectLink link, string fieldId) =>
            ConvertValues(link, fieldId, value => GrimoireObjectSnapshot.TryParseVector(value, out var vector)
                ? (Vector2)vector : Vector2.zero);

        public static IReadOnlyList<Vector3> VectorValues(GrimoireObjectLink link, string fieldId) =>
            ConvertValues(link, fieldId, value => GrimoireObjectSnapshot.TryParseVector(value, out var vector)
                ? vector : Vector3.zero);

        private static IReadOnlyList<T> ConvertValues<T>(GrimoireObjectLink link, string fieldId, Func<string, T> convert)
        {
            var values = StringValues(link, fieldId);
            if (values.Count == 0) return Array.Empty<T>();
            var result = new T[values.Count];
            for (var i = 0; i < result.Length; i++) result[i] = convert(values[i]);
            return result;
        }
    }
}
