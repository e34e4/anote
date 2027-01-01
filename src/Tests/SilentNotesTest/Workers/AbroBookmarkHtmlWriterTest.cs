// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace AnoteTest.Workers
{
    [TestClass]
    public class AbroBookmarkHtmlWriterTest
    {
        [TestMethod]
        public void BuildHtmlDocument_EmbedsStoreBookmarks()
        {
            var store = new AbroBookmarkStoreModel();
            store.Groups["Work"] = "#123456";
            store.Items.Add(new AbroBookmarkItemModel
            {
                Title = "Example",
                Url = "https://example.com/",
                Group = "Work",
                ModifiedAt = DateTime.UtcNow,
            });

            string html = AbroBookmarkHtmlWriter.BuildHtmlDocument(store);

            StringAssert.Contains(html, "Abro bookmarks");
            StringAssert.Contains(html, "Example");
            StringAssert.Contains(html, "https://example.com/");
            StringAssert.Contains(html, "window.AbroBm");
        }

        [TestMethod]
        public void BuildHtmlDocument_UsesEscapedJsonForInlineHandlers()
        {
            var store = new AbroBookmarkStoreModel();
            store.Items.Add(new AbroBookmarkItemModel
            {
                Title = "Example",
                Url = "https://example.com/\" onmouseover=\"alert(1)",
                ModifiedAt = DateTime.UtcNow,
            });

            string html = AbroBookmarkHtmlWriter.BuildHtmlDocument(store);

            StringAssert.Contains(html, "const urlScript = escapeHtml(JSON.stringify(String(bm.url || '')));");
            Assert.IsFalse(html.Contains("const safeUrl = String(bm.url"));
        }

        [TestMethod]
        public void BuildHtmlDocument_EscapesTemplateLiteralInterpolation()
        {
            var store = new AbroBookmarkStoreModel();
            store.Items.Add(new AbroBookmarkItemModel
            {
                Title = "${alert(1)}",
                Url = "https://example.com/",
                ModifiedAt = DateTime.UtcNow,
            });

            string html = AbroBookmarkHtmlWriter.BuildHtmlDocument(store);

            StringAssert.Contains(html, "\\${alert(1)}");
        }

        [TestMethod]
        public void IsEditorUrl_AcceptsOnlyExactInternalDocument()
        {
            Assert.IsTrue(AbroBookmarkHtmlWriter.IsEditorUrl(AbroBookmarkHtmlWriter.EditorUrl));
            Assert.IsFalse(AbroBookmarkHtmlWriter.IsEditorUrl("https://evil.example/abro/bookmarks/_f.html"));
            Assert.IsFalse(AbroBookmarkHtmlWriter.IsEditorUrl("https://appassets.androidplatform.net.evil.example/abro/bookmarks/_f.html"));
            Assert.IsFalse(AbroBookmarkHtmlWriter.IsEditorUrl("https://appassets.androidplatform.net/abro/bookmarks/_f.html?x=1"));
            Assert.IsFalse(AbroBookmarkHtmlWriter.IsEditorUrl("https://appassets.androidplatform.net/abro/bookmarks/_f.html#section"));
            Assert.IsFalse(AbroBookmarkHtmlWriter.IsEditorUrl("https://user@appassets.androidplatform.net/abro/bookmarks/_f.html"));
            Assert.IsFalse(AbroBookmarkHtmlWriter.IsEditorUrl("https://appassets.androidplatform.net:8443/abro/bookmarks/_f.html"));
            Assert.IsFalse(AbroBookmarkHtmlWriter.IsEditorUrl("http://appassets.androidplatform.net/abro/bookmarks/_f.html"));
            Assert.IsFalse(AbroBookmarkHtmlWriter.IsEditorUrl("file:///sdcard/anote/abro/bookmarks/_f.html"));
        }
    }
}
