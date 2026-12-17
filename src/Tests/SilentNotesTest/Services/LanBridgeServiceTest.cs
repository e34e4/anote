using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Models;
using SilentNotes.Services;

namespace AnoteTest.Services
{
    [TestClass]
    public class LanBridgeServiceTest
    {
        private static LanBridgeService CreateService()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            var repoStorage = new Mock<IRepositoryStorageService>();
            repoStorage
                .Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);
            repoStorage.Setup(s => s.GetLocation()).Returns(System.IO.Path.GetTempPath());

            var clipboard = new Mock<IClipboardHistoryService>();
            clipboard.Setup(s => s.LoadHistoryOrDefault()).Returns(new ClipboardHistoryModel());

            return new LanBridgeService(repoStorage.Object, clipboard.Object);
        }

        private static HttpClient CreateNoCookieClient()
        {
            return new HttpClient(new HttpClientHandler { UseCookies = false });
        }

        [TestMethod]
        public async Task Start_EmptyToken_GeneratesRandomTokenAndRejectsUnauthenticated()
        {
            using var service = CreateService();
            service.IdleTimeout = TimeSpan.FromMinutes(5);
            service.Start(0, string.Empty, false);

            Assert.IsTrue(service.IsRunning);
            Assert.IsFalse(string.IsNullOrWhiteSpace(service.AccessToken));
            Assert.IsTrue(service.AccessToken.Length >= 32);

            foreach (string url in service.GetLanUrls())
            {
                Assert.IsFalse(url.Contains("token=", StringComparison.OrdinalIgnoreCase), "URL must not embed token in query string.");
                Assert.IsFalse(url.Contains(service.AccessToken, StringComparison.Ordinal), "URL must not contain the access token.");
            }

            using var client = CreateNoCookieClient();
            using HttpResponseMessage response = await client.GetAsync($"http://127.0.0.1:{service.Port}/api/status");
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [TestMethod]
        public async Task QueryStringToken_IsRejected()
        {
            using var service = CreateService();
            service.IdleTimeout = TimeSpan.FromMinutes(5);
            service.Start(0, "super-secret-token", false);

            using var client = CreateNoCookieClient();
            using HttpResponseMessage response = await client.GetAsync(
                $"http://127.0.0.1:{service.Port}/api/status?token=super-secret-token");
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [TestMethod]
        public async Task HeaderAuth_AcceptsValidTokenAndRejectsInvalid()
        {
            using var service = CreateService();
            service.IdleTimeout = TimeSpan.FromMinutes(5);
            service.Start(0, "super-secret-token", false);

            using var client = CreateNoCookieClient();

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{service.Port}/api/status"))
            {
                req.Headers.Add("X-Anote-Token", "super-secret-token");
                using HttpResponseMessage res = await client.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
                Assert.IsFalse(res.Headers.Contains("Access-Control-Allow-Origin"));
            }

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{service.Port}/api/status"))
            {
                req.Headers.Add("Authorization", "Bearer super-secret-token");
                using HttpResponseMessage res = await client.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
            }

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{service.Port}/api/status"))
            {
                req.Headers.Add("X-Anote-Token", "wrong-token");
                using HttpResponseMessage res = await client.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.Unauthorized, res.StatusCode);
            }
        }

        [TestMethod]
        public async Task SessionExchange_IssuesHttpOnlySameSiteStrictCookieAndSupportsLogout()
        {
            using var service = CreateService();
            service.IdleTimeout = TimeSpan.FromMinutes(5);
            service.Start(0, "my-bridge-token", false);

            using var client = CreateNoCookieClient();
            string baseUrl = $"http://127.0.0.1:{service.Port}";

            // Invalid token fails session creation
            using (var badReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/session"))
            {
                badReq.Headers.Add("X-Anote-Token", "bad");
                using HttpResponseMessage badRes = await client.SendAsync(badReq);
                Assert.AreEqual(HttpStatusCode.Unauthorized, badRes.StatusCode);
            }

            // Valid token issues HttpOnly; SameSite=Strict session cookie
            string cookiePair;
            using (var loginReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/session"))
            {
                loginReq.Headers.Add("X-Anote-Token", "my-bridge-token");
                using HttpResponseMessage loginRes = await client.SendAsync(loginReq);
                Assert.AreEqual(HttpStatusCode.OK, loginRes.StatusCode);
                Assert.IsTrue(loginRes.Headers.TryGetValues("Set-Cookie", out var setCookies));
                string setCookie = setCookies.First();
                Assert.IsTrue(setCookie.Contains("anote_lan_session=", StringComparison.Ordinal));
                Assert.IsTrue(setCookie.Contains("HttpOnly", StringComparison.OrdinalIgnoreCase));
                Assert.IsTrue(setCookie.Contains("SameSite=Strict", StringComparison.OrdinalIgnoreCase));
                cookiePair = setCookie.Split(';')[0].Trim();
            }

            // Cookie authenticates API requests
            using (var statusReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/status"))
            {
                statusReq.Headers.Add("Cookie", cookiePair);
                using HttpResponseMessage statusRes = await client.SendAsync(statusReq);
                Assert.AreEqual(HttpStatusCode.OK, statusRes.StatusCode);
            }

            // Logout invalidates the session
            using (var logoutReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/logout"))
            {
                logoutReq.Headers.Add("Cookie", cookiePair);
                using HttpResponseMessage logoutRes = await client.SendAsync(logoutReq);
                Assert.AreEqual(HttpStatusCode.OK, logoutRes.StatusCode);
            }

            using (var afterLogoutReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/status"))
            {
                afterLogoutReq.Headers.Add("Cookie", cookiePair);
                using HttpResponseMessage afterLogoutRes = await client.SendAsync(afterLogoutReq);
                Assert.AreEqual(HttpStatusCode.Unauthorized, afterLogoutRes.StatusCode);
            }
        }

        [TestMethod]
        public async Task CrossOriginRequests_AreRejectedAndNoWildcardCorsHeader()
        {
            using var service = CreateService();
            service.IdleTimeout = TimeSpan.FromMinutes(5);
            service.Start(0, "cors-test-token", false);

            using var client = CreateNoCookieClient();
            string baseUrl = $"http://127.0.0.1:{service.Port}";

            // Cross-origin request is rejected with 403 and no ACAO header
            using (var foreignReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/status"))
            {
                foreignReq.Headers.Add("Origin", "https://evil.example");
                foreignReq.Headers.Add("X-Anote-Token", "cors-test-token");
                using HttpResponseMessage foreignRes = await client.SendAsync(foreignReq);
                Assert.AreEqual(HttpStatusCode.Forbidden, foreignRes.StatusCode);
                Assert.IsFalse(foreignRes.Headers.Contains("Access-Control-Allow-Origin"));
            }

            // Same-origin request succeeds with no wildcard ACAO header
            using (var sameOriginReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/status"))
            {
                sameOriginReq.Headers.Add("Origin", baseUrl);
                sameOriginReq.Headers.Add("X-Anote-Token", "cors-test-token");
                using HttpResponseMessage sameOriginRes = await client.SendAsync(sameOriginReq);
                Assert.AreEqual(HttpStatusCode.OK, sameOriginRes.StatusCode);
                Assert.IsFalse(sameOriginRes.Headers.Contains("Access-Control-Allow-Origin"));
            }
        }

        [TestMethod]
        public async Task IdleTimeout_AutoStopsAfterInactivity()
        {
            using var service = CreateService();
            service.IdleTimeout = TimeSpan.FromMilliseconds(200);
            var stoppedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Stopped += (_, _) => stoppedTcs.TrySetResult(true);

            service.Start(0, "idle-token", false);
            Assert.IsTrue(service.IsRunning);

            // Wait 120ms and send an authorized request to extend the idle window
            await Task.Delay(120);
            using var client = CreateNoCookieClient();
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{service.Port}/api/status"))
            {
                req.Headers.Add("X-Anote-Token", "idle-token");
                using HttpResponseMessage res = await client.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
            }

            // Should still be running immediately after activity
            Assert.IsTrue(service.IsRunning);

            // After another ~200ms+ of inactivity, server should auto-stop
            bool stopped = await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.IsTrue(stopped);
            Assert.IsFalse(service.IsRunning);
        }

        [TestMethod]
        public async Task NotesApi_ListsLivingNotesAndServesFormatsAndMasksLockedNotes()
        {
            var livingNote = new NoteModel
            {
                HtmlContent = "<h1>Meeting Notes</h1><p>Action items</p>",
                IsPinned = true,
                Tags = new System.Collections.Generic.List<string> { "work" },
            };
            var recycledNote = new NoteModel
            {
                HtmlContent = "<h1>Deleted Note</h1><p>Gone</p>",
                InRecyclingBin = true,
            };
            var lockedNote = new NoteModel
            {
                HtmlContent = "<h1>Top Secret</h1><p>Hidden body</p>",
                SafeId = Guid.NewGuid(),
            };

            NoteRepositoryModel repo = new NoteRepositoryModel();
            repo.Notes.Add(livingNote);
            repo.Notes.Add(recycledNote);
            repo.Notes.Add(lockedNote);

            var repoStorage = new Mock<IRepositoryStorageService>();
            repoStorage
                .Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);
            repoStorage.Setup(s => s.GetLocation()).Returns(System.IO.Path.GetTempPath());

            var clipboard = new Mock<IClipboardHistoryService>();
            clipboard.Setup(s => s.LoadHistoryOrDefault()).Returns(new ClipboardHistoryModel());

            using var service = new LanBridgeService(repoStorage.Object, clipboard.Object);
            service.IdleTimeout = TimeSpan.FromMinutes(5);
            service.Start(0, "notes-token", false);

            using var client = CreateNoCookieClient();
            client.DefaultRequestHeaders.Add("X-Anote-Token", "notes-token");
            string baseUrl = $"http://127.0.0.1:{service.Port}";

            // List excludes recycled note
            string listJson = await client.GetStringAsync($"{baseUrl}/api/notes");
            StringAssert.Contains(listJson, livingNote.Id.ToString());
            StringAssert.Contains(listJson, lockedNote.Id.ToString());
            Assert.IsFalse(listJson.Contains(recycledNote.Id.ToString(), StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(listJson.Contains("Hidden body", StringComparison.Ordinal));

            // Single note in text/markdown/html formats
            string textBody = await client.GetStringAsync($"{baseUrl}/api/notes/{livingNote.Id}?format=text");
            StringAssert.Contains(textBody, "Meeting Notes");
            StringAssert.Contains(textBody, "Action items");

            string htmlBody = await client.GetStringAsync($"{baseUrl}/api/notes/{livingNote.Id}?format=html");
            StringAssert.Contains(htmlBody, "<h1>Meeting Notes</h1>");

            // Locked note does not expose secret body
            string lockedBody = await client.GetStringAsync($"{baseUrl}/api/notes/{lockedNote.Id}");
            Assert.IsFalse(lockedBody.Contains("Hidden body", StringComparison.Ordinal));
            StringAssert.Contains(lockedBody, "protected by a safe");

            // Invalid id -> 400, missing or recycled note -> 404
            using HttpResponseMessage badIdRes = await client.GetAsync($"{baseUrl}/api/notes/not-a-guid");
            Assert.AreEqual(HttpStatusCode.BadRequest, badIdRes.StatusCode);

            using HttpResponseMessage missingRes = await client.GetAsync($"{baseUrl}/api/notes/{recycledNote.Id}");
            Assert.AreEqual(HttpStatusCode.NotFound, missingRes.StatusCode);
        }

        [TestMethod]
        public async Task ClipboardApi_GetAndPostRespectAllowClipboardWrites()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            var repoStorage = new Mock<IRepositoryStorageService>();
            repoStorage
                .Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);
            repoStorage.Setup(s => s.GetLocation()).Returns(System.IO.Path.GetTempPath());

            var history = new ClipboardHistoryModel();
            history.Items.Add(new ClipboardItemModel { Text = "visible clip", IsDeleted = false });
            history.Items.Add(new ClipboardItemModel { Text = "deleted clip", IsDeleted = true });

            var clipboard = new Mock<IClipboardHistoryService>();
            clipboard.Setup(s => s.LoadHistoryOrDefault()).Returns(history);

            using var service = new LanBridgeService(repoStorage.Object, clipboard.Object);
            service.IdleTimeout = TimeSpan.FromMinutes(5);
            service.Start(0, "clip-token", allowClipboardWrites: false);

            using var client = CreateNoCookieClient();
            client.DefaultRequestHeaders.Add("X-Anote-Token", "clip-token");
            string baseUrl = $"http://127.0.0.1:{service.Port}";

            string clipJson = await client.GetStringAsync($"{baseUrl}/api/clipboard");
            StringAssert.Contains(clipJson, "visible clip");
            Assert.IsFalse(clipJson.Contains("deleted clip", StringComparison.Ordinal));

            // Writes disabled -> 403
            using (var content = new StringContent("{\"text\":\"from-pc\"}", System.Text.Encoding.UTF8, "application/json"))
            using (HttpResponseMessage res = await client.PostAsync($"{baseUrl}/api/clipboard", content))
            {
                Assert.AreEqual(HttpStatusCode.Forbidden, res.StatusCode);
            }

            // Restart with writes enabled
            service.Start(0, "clip-token", allowClipboardWrites: true);
            baseUrl = $"http://127.0.0.1:{service.Port}";

            using (var emptyContent = new StringContent("   ", System.Text.Encoding.UTF8, "text/plain"))
            using (HttpResponseMessage res = await client.PostAsync($"{baseUrl}/api/clipboard", emptyContent))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, res.StatusCode);
            }

            using (var jsonContent = new StringContent("{\"text\":\"from-json\"}", System.Text.Encoding.UTF8, "application/json"))
            using (HttpResponseMessage res = await client.PostAsync($"{baseUrl}/api/clipboard", jsonContent))
            {
                Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
            }

            using (var plainContent = new StringContent("from-plain", System.Text.Encoding.UTF8, "text/plain"))
            using (HttpResponseMessage res = await client.PostAsync($"{baseUrl}/api/clipboard", plainContent))
            {
                Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
            }

            clipboard.Verify(c => c.AddText("from-json", 500), Times.Once);
            clipboard.Verify(c => c.AddText("from-plain", 500), Times.Once);
        }

        [TestMethod]
        public async Task RepositorySyncApi_PutGetStatusAndDeleteLifecycle()
        {
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "anote-lan-test-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempDir);
            try
            {
                NoteRepositoryModel repo = new NoteRepositoryModel();
                var repoStorage = new Mock<IRepositoryStorageService>();
                repoStorage
                    .Setup(s => s.LoadRepositoryOrDefault(out repo))
                    .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);
                repoStorage.Setup(s => s.GetLocation()).Returns(tempDir);

                var clipboard = new Mock<IClipboardHistoryService>();
                clipboard.Setup(s => s.LoadHistoryOrDefault()).Returns(new ClipboardHistoryModel());

                using var service = new LanBridgeService(repoStorage.Object, clipboard.Object);
                service.IdleTimeout = TimeSpan.FromMinutes(5);
                service.Start(0, "sync-token", false);

                using var client = CreateNoCookieClient();
                client.DefaultRequestHeaders.Add("X-Anote-Token", "sync-token");
                string baseUrl = $"http://127.0.0.1:{service.Port}";

                // Initially absent
                string initialStatus = await client.GetStringAsync($"{baseUrl}/api/repository/status");
                StringAssert.Contains(initialStatus, "\"exists\":false");

                using (HttpResponseMessage getMissing = await client.GetAsync($"{baseUrl}/api/repository"))
                    Assert.AreEqual(HttpStatusCode.NotFound, getMissing.StatusCode);

                // Empty PUT -> 400
                using (var emptyPut = new ByteArrayContent(Array.Empty<byte>()))
                using (HttpResponseMessage emptyRes = await client.PutAsync($"{baseUrl}/api/repository", emptyPut))
                    Assert.AreEqual(HttpStatusCode.BadRequest, emptyRes.StatusCode);

                // Valid PUT -> 200, status shows exists:true, GET returns exact payload
                byte[] payload = new byte[] { 1, 2, 3, 4, 5, 42, 99 };
                using (var putContent = new ByteArrayContent(payload))
                using (HttpResponseMessage putRes = await client.PutAsync($"{baseUrl}/api/repository", putContent))
                    Assert.AreEqual(HttpStatusCode.OK, putRes.StatusCode);

                string presentStatus = await client.GetStringAsync($"{baseUrl}/api/repository/status");
                StringAssert.Contains(presentStatus, "\"exists\":true");
                StringAssert.Contains(presentStatus, "\"size\":7");

                byte[] downloaded = await client.GetByteArrayAsync($"{baseUrl}/api/repository");
                CollectionAssert.AreEqual(payload, downloaded);

                // DELETE removes the shared repository
                using (HttpResponseMessage delRes = await client.DeleteAsync($"{baseUrl}/api/repository"))
                    Assert.AreEqual(HttpStatusCode.OK, delRes.StatusCode);

                using (HttpResponseMessage afterDel = await client.GetAsync($"{baseUrl}/api/repository"))
                    Assert.AreEqual(HttpStatusCode.NotFound, afterDel.StatusCode);
            }
            finally
            {
                if (System.IO.Directory.Exists(tempDir))
                    System.IO.Directory.Delete(tempDir, true);
            }
        }
    }
}
