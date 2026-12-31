// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using SilentNotes.Models;
using SilentNotes.Workers;
using TL;
using WTelegram;

namespace SilentNotes.Services
{
    /// <summary>
    /// Cross-platform WTelegramClient implementation of <see cref="ITelegramService"/>.
    /// Privacy: asserts offline after connect and every ~4 minutes; never sends typing or online;
    /// never calls Stories_* read APIs; marks history read only via <see cref="MarkChatReadOnInteractAsync"/>.
    /// Media is never auto-downloaded.
    /// </summary>
    public abstract partial class TelegramServiceBase : ITelegramService
    {
#if RELEASE
        private const string StoreFileName = "anote_telegram_store.xml";
#else
        private const string StoreFileName = "anote_telegram_store_dev.xml";
#endif

        private static readonly TimeSpan OfflineRefreshInterval = TimeSpan.FromMinutes(4);
        private static readonly TimeSpan BackgroundUpdateDrainDelay = TimeSpan.FromSeconds(3);
        /// <summary>Fail fast on flaky networks so the UI never sits on a spinner forever.</summary>
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(12);
        private static readonly TimeSpan NetworkOperationTimeout = TimeSpan.FromSeconds(15);

        /// <summary>
        /// Process-wide tracker of account ids that currently have an active WTelegramClient session,
        /// so a WorkManager worker running in the same process never opens a duplicate .session handle.
        /// </summary>
        private static readonly ConcurrentDictionary<string, byte> ActiveSessionAccountIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        private readonly IXmlFileService _xmlFileService;
        private readonly IDataProtectionService _dataProtectionService;
        private readonly IInternetStateService _internetStateService;
        private readonly object _gate = new object();
        private readonly SemaphoreSlim _connectGate = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<string, AccountRuntime> _runtimes = new ConcurrentDictionary<string, AccountRuntime>(StringComparer.Ordinal);

        private LoginContext _pendingLogin;
        private TelegramAuthState _pendingAuthState = TelegramAuthState.LoggedOut;
        private string _lastCodeDeliveryHint = string.Empty;
        private string _lastQrLoginUrl = string.Empty;
        private CancellationTokenSource _qrLoginCts;
        private TaskCompletionSource<string> _passwordPromptTcs;
        private bool _disposed;
        private static Action<int, string> _activeLogSink;

        /// <inheritdoc/>
        public string LastCodeDeliveryHint => _lastCodeDeliveryHint ?? string.Empty;

        /// <inheritdoc/>
        public string LastQrLoginUrl => _lastQrLoginUrl ?? string.Empty;

        protected TelegramServiceBase(
            IXmlFileService xmlFileService,
            IDataProtectionService dataProtectionService,
            IInternetStateService internetStateService = null)
        {
            _xmlFileService = xmlFileService;
            _dataProtectionService = dataProtectionService;
            _internetStateService = internetStateService;
            EnsureCompatibleLogging();
            _activeLogSink = OnWTelegramLog;
            EnsureCompatibleLogging();
        }

        /// <summary>
        /// Install a console-free WTelegram logger before any <see cref="Client"/> is constructed.
        /// Android/MAUI throws <see cref="PlatformNotSupportedException"/> (Arg_PlatformNotSupported)
        /// when WTelegram's default logger touches <c>Console.ForegroundColor</c>.
        /// </summary>
        static TelegramServiceBase()
        {
            EnsureCompatibleLogging();
        }

        /// <inheritdoc/>
        public bool HasPendingLogin => _pendingLogin != null;

        /// <summary>
        /// Android/MAUI does not support Console.ForegroundColor used by WTelegram's default logger
        /// (throws PlatformNotSupportedException / Arg_PlatformNotSupported when creating a Client).
        /// Must be installed before every <see cref="Client"/> construction — the default logger
        /// can reappear across assembly load contexts / secondary Android service hosts.
        /// </summary>
        private static void EnsureCompatibleLogging()
        {
            Helpers.Log = (level, message) =>
            {
                try
                {
                    // Always avoid Console.* here. Debug + optional sink + durable file for ADB.
                    System.Diagnostics.Debug.WriteLine("[WTelegram " + level + "] " + message);
                    _activeLogSink?.Invoke(level, message);
                    TryAppendWTelegramLog(level, message);
                }
                catch
                {
                }
            };
        }

        private static void TryAppendWTelegramLog(int level, string message)
        {
            try
            {
                string root = AnotePaths.Tg;
                if (string.IsNullOrEmpty(root))
                    return;
                Directory.CreateDirectory(root);
                string path = Path.Combine(root, "wtelegram.log");
                string line = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
                    + " [" + level + "] " + (message ?? string.Empty) + Environment.NewLine;
                File.AppendAllText(path, line);
            }
            catch
            {
            }
        }

        /// <inheritdoc/>
        public void OpenOfficialTelegramApp()
        {
            OpenOfficialTelegramAppCore();
        }

        /// <inheritdoc/>
        public void OpenOfficialTelegramDevices()
        {
            OpenOfficialTelegramDevicesCore();
        }

        /// <summary>Platform implementation that brings the official Telegram app to the foreground.</summary>
        protected virtual void OpenOfficialTelegramAppCore()
        {
        }

        /// <summary>Platform hook to open Telegram Settings → Devices (Link Desktop Device).</summary>
        protected virtual void OpenOfficialTelegramDevicesCore()
        {
            OpenOfficialTelegramAppCore();
        }

        /// <summary>App-private directory for the XML account store.</summary>
        protected abstract string GetStoreDirectory();

        /// <summary>
        /// External tg root (<see cref="Workers.AnotePaths.Tg"/>). Downloads go here; cache/sessions under root/cache.
        /// </summary>
        protected abstract string GetExternalTgRoot();

        /// <summary>Platform hook for incoming Telegram message notifications (Android posts a system notification).</summary>
        protected virtual void ShowIncomingMessageNotification(string title, string body, string chatKey, bool silent)
        {
        }

        /// <inheritdoc/>
        public event Action ChatsChanged;

        /// <inheritdoc/>
        public event Action<string> MessagesChanged;

        /// <inheritdoc/>
        public event Action AuthChanged;

        /// <inheritdoc/>
        public event Action<TelegramMessageModel> MentionOrReplyReceived;

        /// <inheritdoc/>
        public void EnsureDirectories()
        {
            try
            {
                string root = GetExternalTgRoot();
                Directory.CreateDirectory(root);
                Directory.CreateDirectory(GetCacheDirectory());
                Directory.CreateDirectory(GetStoreDirectory());
                Directory.CreateDirectory(GetSessionsDirectory());
                Directory.CreateDirectory(GetLegacyExternalSessionsDirectory());
                // Best-effort migrate any leftover session files into private storage.
                try
                {
                    string legacy = GetLegacyExternalSessionsDirectory();
                    if (Directory.Exists(legacy))
                    {
                        foreach (string file in Directory.GetFiles(legacy, "*.session"))
                        {
                            string dest = Path.Combine(GetSessionsDirectory(), Path.GetFileName(file));
                            if (!File.Exists(dest))
                                File.Copy(file, dest, overwrite: false);
                        }
                    }
                }
                catch (Exception)
                {
                }
            }
            catch (Exception)
            {
            }
        }

        /// <inheritdoc/>
        public TelegramStoreModel LoadStore()
        {
            try
            {
                string filePath = Path.Combine(GetStoreDirectory(), StoreFileName);
                if (_xmlFileService.TryLoad(filePath, out XDocument xml))
                {
                    var store = XmlUtils.DeserializeFromXmlDocument<TelegramStoreModel>(xml);
                    if (store != null)
                    {
                        UnprotectSecret(store.EncryptedApiHash, value => store.ApiHash = value);
                        UnprotectSecret(store.EncryptedMtProxySecret, value => store.MtProxySecret = value);
                        return store;
                    }
                }
            }
            catch (Exception)
            {
            }
            return new TelegramStoreModel();
        }

        /// <inheritdoc/>
        public bool SaveStore(TelegramStoreModel store)
        {
            if (store == null)
                return false;

            try
            {
                if (_dataProtectionService != null)
                {
                    store.EncryptedApiHash = ProtectSecret(store.ApiHash);
                    store.EncryptedMtProxySecret = ProtectSecret(store.MtProxySecret);
                }

                string dir = GetStoreDirectory();
                Directory.CreateDirectory(dir);
                string filePath = Path.Combine(dir, StoreFileName);
                return _xmlFileService.TrySerializeAndSave(filePath, store);
            }
            catch (Exception)
            {
                return false;
            }
        }


        private static async Task<T> WithTimeout<T>(
            Task<T> task,
            TimeSpan timeout,
            string timeoutMessage,
            CancellationToken cancellationToken)
        {
            if (task == null)
                throw new ArgumentNullException(nameof(task));

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task delayTask = Task.Delay(timeout, delayCts.Token);
            Task completed = await Task.WhenAny(task, delayTask).ConfigureAwait(false);
            if (completed != task)
            {
                ObserveFaultedTask(task);
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException(timeoutMessage);
            }
            delayCts.Cancel();
            return await task.ConfigureAwait(false);
        }

        private static async Task WithTimeout(
            Task task,
            TimeSpan timeout,
            string timeoutMessage,
            CancellationToken cancellationToken)
        {
            if (task == null)
                throw new ArgumentNullException(nameof(task));

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task delayTask = Task.Delay(timeout, delayCts.Token);
            Task completed = await Task.WhenAny(task, delayTask).ConfigureAwait(false);
            if (completed != task)
            {
                ObserveFaultedTask(task);
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException(timeoutMessage);
            }
            delayCts.Cancel();
            await task.ConfigureAwait(false);
        }

        private static void ObserveFaultedTask(Task task)
        {
            if (task == null)
                return;
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }


        /// <inheritdoc/>
        public void Dispose()
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;

            await CancelLoginAsync().ConfigureAwait(false);
            foreach (string id in _runtimes.Keys.ToList())
                await DisconnectAccountAsync(id).ConfigureAwait(false);
        }


        // ---- privacy ----

        private static async Task AssertOfflineAsync(Client client)
        {
            if (client == null)
                return;
            try
            {
                // Go offline immediately after connect / login. Never set online.
                // Short timeout — must never block the UI/timer thread on bad networks.
                await WithTimeout(
                    client.Account_UpdateStatus(offline: true),
                    TimeSpan.FromSeconds(5),
                    "offline status timeout",
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        private void StartOfflineTimer(AccountRuntime runtime)
        {
            StopOfflineTimer(runtime);
            runtime.OfflineTimer = new Timer(async _ =>
            {
                try
                {
                    if (runtime.Client != null)
                        await AssertOfflineAsync(runtime.Client).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }, null, OfflineRefreshInterval, OfflineRefreshInterval);
        }

        private static void StopOfflineTimer(AccountRuntime runtime)
        {
            Timer timer = Interlocked.Exchange(ref runtime.OfflineTimer, null);
            timer?.Dispose();
        }


        private bool TryGetRuntime(string accountId, out AccountRuntime runtime)
        {
            if (string.IsNullOrEmpty(accountId))
                accountId = LoadStore().ActiveAccountId;
            if (string.IsNullOrEmpty(accountId))
            {
                runtime = null;
                return false;
            }
            return _runtimes.TryGetValue(accountId, out runtime);
        }

        private void SetPendingAuth(TelegramAuthState state)
        {
            _pendingAuthState = state;
            RaiseAuthChanged();
        }

        private void RaiseChatsChanged() => ChatsChanged?.Invoke();

        private void RaiseMessagesChanged(string chatKey) => MessagesChanged?.Invoke(chatKey);

        private void RaiseAuthChanged() => AuthChanged?.Invoke();

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(TelegramServiceBase));
        }

        private string ProtectSecret(string value)
        {
            if (_dataProtectionService == null || string.IsNullOrEmpty(value))
                return null;
            return _dataProtectionService.Protect(Encoding.UTF8.GetBytes(value));
        }

        private void UnprotectSecret(string encrypted, Action<string> assign)
        {
            if (string.IsNullOrEmpty(encrypted) || _dataProtectionService == null)
                return;
            try
            {
                byte[] raw = _dataProtectionService.Unprotect(encrypted);
                if (raw != null)
                    assign(Encoding.UTF8.GetString(raw));
            }
            catch (Exception)
            {
            }
        }

        private sealed class LoginContext
        {
            public TelegramAccountModel Account;
            public Client Client;
            public TelegramStoreModel Store;
            public string PhoneCodeHash;
            public Auth_SentCode LastSentCode;
            public bool IsQrLogin;
        }

        /// <summary>
        /// Returns whether an incoming Telegram message should post a system notification.
        /// Open chats never notify; muted chats notify only for mentions or replies to us.
        /// </summary>
        public static bool ShouldNotifyIncomingMessage(bool isOpen, bool isMuted, bool isMention, bool isReplyToUs)
            => !isOpen && (!isMuted || isMention || isReplyToUs);

        private sealed class AccountRuntime
        {
            public string AccountId;
            public TelegramAccountModel Account;
            public Client Client;
            public UpdateManager UpdateManager;
            public TelegramAuthState AuthState = TelegramAuthState.LoggedOut;
            public bool IsBackgroundCheck;
            public int BackgroundNotificationsPosted;
            public readonly object Gate = new object();
            public readonly List<TelegramChatModel> Chats = new List<TelegramChatModel>();
            public readonly List<TelegramMessageModel> Messages = new List<TelegramMessageModel>();
            public string OpenChatKey;
            public bool HasMoreMessages;
            public Timer OfflineTimer;
            public readonly ConcurrentDictionary<long, User> Users = new ConcurrentDictionary<long, User>();
            public readonly ConcurrentDictionary<long, ChatBase> ChatsById = new ConcurrentDictionary<long, ChatBase>();
            public readonly ConcurrentDictionary<string, IPeerInfo> PeerByChatKey = new ConcurrentDictionary<string, IPeerInfo>(StringComparer.Ordinal);
            public readonly ConcurrentDictionary<string, object> MediaCache = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
        }
    }
}
