using System;
using System.Collections.Generic;
using Grimoire.PluginV2.Editor;
using Grimoire.PluginV2.Internal;
using NUnit.Framework;
using UnityEngine;

namespace Grimoire.PluginV2.Tests
{
    public class GrimoireLocalizationTests
    {
        [TearDown]
        public void TearDown()
        {
            GrimoireLocalization.EditorLanguageResolver = null;
            GrimoireLocalization.SetRuntimeLanguage("");
            GrimoireStrings.Reload();
        }

        [Test]
        public void SyncedStringsResolveTranslationsAndRejectAmbiguousShortKeys()
        {
            var library = ScriptableObject.CreateInstance<GrimoireStringLibrary>();
            try
            {
                library.SetSyncedData("game", new List<GrimoireStringEntry>
                {
                    new GrimoireStringEntry("first", "general/UI_Start_001", "UI_Start_001", "Start",
                        new List<GrimoireLocalizedText> { new GrimoireLocalizedText("nl", "Sta<br />op<br>") }, "de"),
                    new GrimoireStringEntry("second", "menu/UI_Start_001", "UI_Start_001", "Start menu",
                        new List<GrimoireLocalizedText>()),
                });
                GrimoireStrings.Library = library;

                Assert.AreEqual("Sta\nop", GrimoireStrings.Get("general/UI_Start_001", "nl"));
                Assert.AreEqual("Start", GrimoireStrings.Get("first", "DE"));
                Assert.IsTrue(GrimoireStrings.TryGet("first", out var missing, "fr"));
                Assert.AreEqual("-no translation yet-", missing);
                Assert.IsFalse(GrimoireStrings.TryGet("UI_Start_001", out _));
            }
            finally
            {
                GrimoireStrings.Reload();
                UnityEngine.Object.DestroyImmediate(library);
            }
        }

        [Test]
        public void ResolveUsesEditorLanguageAndFallsBackToSource()
        {
            GrimoireLocalization.EditorLanguageResolver = () => "de";
            var rows = new List<GrimoireLocalizedText>
            {
                new GrimoireLocalizedText("de", "Hallo"),
            };

            Assert.AreEqual("Hallo", GrimoireLocalization.Resolve("Hello", rows));
            Assert.AreEqual("Hello", GrimoireLocalization.Resolve("Hello", rows, "fr"));
        }

        [Test]
        public void RuntimeLanguageRaisesChangeAndResolves()
        {
            var changed = 0;
            Action onChanged = () => changed++;
            GrimoireLocalization.LanguageChanged += onChanged;

            try
            {
                GrimoireLocalization.SetRuntimeLanguage("fr");

                Assert.AreEqual("fr", GrimoireLocalization.ActiveLanguage);
                Assert.AreEqual(1, changed);
            }
            finally
            {
                GrimoireLocalization.LanguageChanged -= onChanged;
            }
        }

        [Test]
        public void ObjectDisplayValueDoesNotReplaceRawLogicValue()
        {
            var snapshot = new GrimoireObjectSnapshot();
            var field = new GrimoireCachedField
            {
                FieldId = "title",
                Kind = "text",
                Value = "Source",
            };
            field.SetLocalizedValues("de", "Übersetzt", new List<string>());
            snapshot.Fields.Add(field);

            Assert.IsTrue(snapshot.TryGetString("title", out var raw));
            Assert.IsTrue(snapshot.TryGetDisplayString("title", out var display, "de"));
            Assert.AreEqual("Source", raw);
            Assert.AreEqual("Übersetzt", display);
        }

        [Test]
        public void VariableElementUsesLocalizedDisplayButSourceLookupName()
        {
            var element = new GrimoireVariableElement(
                "mood-happy",
                "Happy",
                "",
                null,
                "happy-string",
                localizedNames: new List<GrimoireLocalizedText>
                {
                    new GrimoireLocalizedText("de", "Glücklich"),
                });

            Assert.AreEqual("Happy", element.Name);
            Assert.AreEqual("Glücklich", element.GetDisplayName("de"));
        }

        [TestCase("Ja, ik zou het graag oprapen<br>", "Ja, ik zou het graag oprapen")]
        [TestCase("One<BR/>Two<br />Three<br> \t<BR/>\r\n", "One\nTwo\nThree")]
        [TestCase("<b>One</b><br><br>Two", "<b>One</b>\n\nTwo")]
        [TestCase("One\r\nTwo\n", "One\r\nTwo\n")]
        [TestCase(" \t", "-no translation yet-")]
        [TestCase("<br><br />", "-no translation yet-")]
        [TestCase(null, "-no translation yet-")]
        public void DialogAndStringLookupsFormatTranslatedText(string translation, string expected)
        {
            var rows = new List<GrimoireDialogTranslation>
            {
                new GrimoireDialogTranslation { languageCode = "nl", text = translation },
            };
            var entry = new GrimoireStringEntry("test", "test", "test", "Source",
                new List<GrimoireLocalizedText> { new GrimoireLocalizedText("nl", translation) });

            Assert.AreEqual(expected, GrimoireDialogLocalization.Text("Source", rows, "NL"));
            Assert.AreEqual(expected, entry.GetText("NL"));
        }

        [Test]
        public void DialogDistinguishesSourceLanguageFromMissingTranslation()
        {
            const string source = "Die Tür<br>ist offen.<br>";
            Assert.AreEqual("Die Tür\nist offen.", GrimoireDialogLocalization.Text(source, null, ""));
            Assert.AreEqual("Die Tür\nist offen.", GrimoireDialogLocalization.Text(source, null, "DE", "de"));
            Assert.AreEqual("-no translation yet-", GrimoireDialogLocalization.Text(source, null, "en", "de"));
        }

        [Test]
        public void ApiStringPreviewFormatsTranslationsAndMarksEmptyCopy()
        {
            var resource = new StringResource
            {
                source_text = "Hello",
                translations = new[]
                {
                    new StringTranslation { language_code = "nl", translated_text = "Hallo<br>" },
                    new StringTranslation { language_code = "fr", translated_text = "" },
                },
            };

            Assert.AreEqual("Hallo", GrimoireTranslationCatalog.DisplayText(resource, "NL"));
            Assert.AreEqual("-no translation yet-", GrimoireTranslationCatalog.DisplayText(resource, "fr"));
            Assert.AreEqual("Hello", GrimoireTranslationCatalog.DisplayText(resource, ""));
        }

        [Test]
        public void LinkedStringPreviewAndRuntimeUseTheLocalCopyForDisplay()
        {
            var gameObject = new GameObject("localized-text");
            try
            {
                var link = gameObject.AddComponent<GrimoireTextLink>();
                link.SourceLanguage = "en";
                link.SourceText = "Open<br>";
                link.ReplaceTranslations(new List<GrimoireLinkedTranslation>
                {
                    new GrimoireLinkedTranslation { LanguageCode = "nl", LocalText = "Doe<br>open<br>" },
                });
                Assert.AreEqual("Doe\nopen", link.GetResolvedText("nl"));
                Assert.AreEqual("Doe\nopen", link.GetPreviewText("nl"));
                Assert.AreEqual("Doe<br>open<br>", link.Translations[0].LocalText);
                Assert.AreEqual("Open", link.GetResolvedText("en"));
                Assert.AreEqual("-no translation yet-", link.GetResolvedText("fr"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(gameObject);
            }
        }

        [Test]
        public void SyncEverythingDeduplicatesUnityObjects()
        {
            var gameObject = new GameObject("translation-test");
            try
            {
                var distinct = GrimoireSyncEverything.Distinct(new[]
                {
                    gameObject,
                    gameObject,
                    (GameObject)null,
                });
                Assert.AreEqual(1, distinct.Count);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(gameObject);
            }
        }

        [Test]
        public void UnityObjectIdDistinguishesObjectsInBothEditorIdApis()
        {
            var first = new GameObject("first-id-test");
            var second = new GameObject("second-id-test");
            try
            {
                var firstId = UnityObjectId.Of(first);
                Assert.IsTrue(firstId.IsValid);
                Assert.AreEqual(firstId, UnityObjectId.Of(first));
                Assert.AreNotEqual(firstId, UnityObjectId.Of(second));
                Assert.IsFalse(default(UnityObjectId).IsValid);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(first);
                UnityEngine.Object.DestroyImmediate(second);
            }
        }

        [Test]
        public void ObjectRefreshKeepsOnlyActualLocalDeviations()
        {
            var gameObject = new GameObject("object-refresh-test");
            try
            {
                var link = gameObject.AddComponent<GrimoireObjectLink>();
                GrimoireLinkedFieldStore.ApplyFromDocument(
                    link, EditableTextDocument("old"), preserveLocalEdits: false);
                GrimoireLinkedFieldStore.ApplyFromDocument(
                    link, EditableTextDocument("new"), preserveLocalEdits: true);

                Assert.IsTrue(link.TryGetLinkedField("title", out var field));
                Assert.AreEqual("new", field.GrimoireValue);
                Assert.AreEqual("new", field.LocalValue);
                Assert.IsFalse(field.IsDeviated);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(gameObject);
            }
        }

        [Test]
        public void TextRefreshRetainsLocallyEditedRemoteMissingLocale()
        {
            var gameObject = new GameObject("text-refresh-test");
            try
            {
                var link = gameObject.AddComponent<GrimoireTextLink>();
                link.ReplaceTranslations(new List<GrimoireLinkedTranslation>
                {
                    new GrimoireLinkedTranslation
                    {
                        LanguageCode = "de",
                        GrimoireText = "Server",
                        LocalText = "Local edit",
                    },
                });

                GrimoireTextLinkStore.ApplyFromResource(
                    link,
                    new StringResource
                    {
                        id = "line",
                        source_text = "Source",
                        translations = new StringTranslation[0],
                    },
                    preserveLocalEdits: true);

                Assert.AreEqual(1, link.Translations.Count);
                Assert.AreEqual("Local edit", link.Translations[0].LocalText);
                Assert.IsTrue(link.Translations[0].IsDeviated);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(gameObject);
            }
        }

        [Test]
        public void TextLinkPreviewAlwaysUsesGameLanguageSetting()
        {
            var gameObject = new GameObject("language-setting-test");
            try
            {
                var link = gameObject.AddComponent<GrimoireTextLink>();
                link.PreviewLanguage = "legacy-object-override";
                Assert.AreEqual(GrimoireSettings.Locale,
                    GrimoireTextLinkStore.ResolvePreviewLanguage(link));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(gameObject);
            }
        }

        private static ObjectViewDocument EditableTextDocument(string text)
        {
            return new ObjectViewDocument
            {
                sections = new[]
                {
                    new ViewSection
                    {
                        fields = new[]
                        {
                            new ViewField
                            {
                                id = "title",
                                label = "Title",
                                kind = "text",
                                hints = new FieldHints { game_engine_editable = true },
                                values = new[]
                                {
                                    new ViewValue
                                    {
                                        plain = text,
                                        text = new TextPayload { content = text },
                                    },
                                },
                            },
                        },
                    },
                },
            };
        }
    }
}
