// Copyright © 2025 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Services;
using SilentNotes.Workers;

namespace AnoteTest.Workers
{
    [TestClass]
    public class UrlActionHelpersTest
    {
        [TestMethod]
        public void ContainsOpenableUrl_FindsHttpLinkInText()
        {
            Assert.IsTrue(UrlActionHelpers.ContainsOpenableUrl("see https://example.com/path today"));
        }

        [TestMethod]
        public void OpenFirstUrl_OpensFirstLink()
        {
            var browser = new Mock<INativeBrowserService>();
            UrlActionHelpers.OpenFirstUrl(browser.Object, "a https://example.com b https://other.test");
            browser.Verify(b => b.OpenWebsite("https://example.com"), Times.Once);
        }

        [TestMethod]
        public void TryGetFirstOpenableUrl_RejectsNonHttpSchemesInText()
        {
            Assert.IsFalse(UrlActionHelpers.TryGetFirstOpenableUrl("mailto:test@example.com", out _));
        }
    }
}
