using Grimoire.PluginV2.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Grimoire.PluginV2.Tests
{
    public class GrimoireApiEndpointTests
    {
        [Test]
        public void EditorIgnoresSavedLocalhostUrl()
        {
            var key = $"GrimoireV2_{PlayerSettings.productGUID}_ApiBaseUrl";
            var previous = EditorPrefs.HasKey(key) ? EditorPrefs.GetString(key) : null;
            try
            {
                EditorPrefs.SetString(key, "http://127.0.0.1:3187");
                Assert.AreEqual("https://api.usegrimoire.com", GrimoireSettings.ApiBaseUrl);
            }
            finally
            {
                if (previous == null) EditorPrefs.DeleteKey(key);
                else EditorPrefs.SetString(key, previous);
            }
        }

        [Test]
        public void SessionTrackerIgnoresSerializedLocalhostUrl()
        {
            var gameObject = new GameObject();
            try
            {
                var tracker = gameObject.AddComponent<GrimoireSessionTracker>();
                EditorJsonUtility.FromJsonOverwrite("{\"_apiBaseUrl\":\"http://127.0.0.1:3187/api\"}", tracker);
                Assert.AreEqual("https://api.usegrimoire.com/api", tracker.ApiBaseUrl);
            }
            finally
            {
                Object.DestroyImmediate(gameObject);
            }
        }
    }
}
