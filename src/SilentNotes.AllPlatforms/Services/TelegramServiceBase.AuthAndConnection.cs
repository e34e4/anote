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
    public abstract partial class TelegramServiceBase
    {
        /// <inheritdoc/>
        public TelegramAuthState GetAuthState(string accountId = null)
        {
            if (string.IsNullOrEmpty(accountId))
            {
                if (_pendingLogin != null)
                    return _pendingAuthState;
                accountId = LoadStore().ActiveAccountId;
            }

            if (string.IsNullOrEmpty(accountId))
            {
                var store = LoadStore();
                if (store.ApiId <= 0 || string.IsNullOrWhiteSpace(store.ApiHash))
                    return TelegramAuthState.NeedApiCredentials;
                return store.Accounts.Count == 0 ? TelegramAuthState.LoggedOut : TelegramAuthState.LoggedOut;
            }

            if (_runtimes.TryGetValue(accountId, out AccountRuntime runtime))
                return runtime.AuthState;

            return TelegramAuthState.LoggedOut;
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> StartAddAccountAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var store = LoadStore();
            if (store.ApiId <= 0 || string.IsNullOrWhiteSpace(store.ApiHash))
            {
                SetPendingAuth(TelegramAuthState.NeedApiCredentials);
                return TelegramOperationResult.Fail("API credentials are required.", TelegramAuthState.NeedApiCredentials);
            }

            await CancelLoginAsync().ConfigureAwait(false);

            EnsureDirectories();
            var account = new TelegramAccountModel
            {
                SessionFileName = accountSessionFileName(Guid.NewGuid().ToString("N")),
            };

            Client client;
            try
            {
                client = CreateClient(store, account);
            }
            catch (Exception ex)
            {
                SetPendingAuth(TelegramAuthState.Error);
                return TelegramOperationResult.Fail(ex.Message, TelegramAuthState.Error);
            }

            _lastCodeDeliveryHint = string.Empty;
            _lastQrLoginUrl = string.Empty;
            _activeLogSink = OnWTelegramLog;
            client.OnOther += OnPendingLoginOther;
            _pendingLogin = new LoginContext { Account = account, Client = client, Store = store };
            SetPendingAuth(TelegramAuthState.NeedPhone);
            return TelegramOperationResult.Ok(TelegramAuthState.NeedPhone);
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> StartQrLoginAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var store = LoadStore();
            if (store.ApiId <= 0 || string.IsNullOrWhiteSpace(store.ApiHash))
            {
                SetPendingAuth(TelegramAuthState.NeedApiCredentials);
                return TelegramOperationResult.Fail("API credentials are required.", TelegramAuthState.NeedApiCredentials);
            }

            await CancelLoginAsync().ConfigureAwait(false);

            EnsureDirectories();
            var account = new TelegramAccountModel
            {
                SessionFileName = accountSessionFileName(Guid.NewGuid().ToString("N")),
            };

            Client client;
            try
            {
                client = CreateClient(store, account);
            }
            catch (Exception ex)
            {
                SetPendingAuth(TelegramAuthState.Error);
                return TelegramOperationResult.Fail(ex.Message, TelegramAuthState.Error);
            }

            _lastCodeDeliveryHint =
                "Scan this QR with official Telegram: Settings → Devices → Link Desktop Device. "
                + "SMS codes are not sent to third-party apps (since 2023). Split-screen or another device works best.";
            _lastQrLoginUrl = string.Empty;
            _activeLogSink = OnWTelegramLog;
            _pendingLogin = new LoginContext { Account = account, Client = client, Store = store, IsQrLogin = true };
            SetPendingAuth(TelegramAuthState.NeedQr);
            RaiseAuthChanged();

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _qrLoginCts = cts;
            _ = RunQrLoginAsync(client, cts.Token);
            return TelegramOperationResult.Ok(TelegramAuthState.NeedQr, _lastCodeDeliveryHint);
        }

        private async Task RunQrLoginAsync(Client client, CancellationToken ct)
        {
            try
            {
                User me = await client.LoginWithQRCode(
                    url =>
                    {
                        _lastQrLoginUrl = url ?? string.Empty;
                        Helpers.Log(3, "QR login URL refreshed");
                        if (_pendingAuthState == TelegramAuthState.NeedQr
                            || _pendingAuthState == TelegramAuthState.Connecting)
                        {
                            SetPendingAuth(TelegramAuthState.NeedQr);
                        }
                        RaiseAuthChanged();
                    },
                    except_ids: null,
                    logoutFirst: true,
                    ct: ct).ConfigureAwait(false);

                if (me == null || ct.IsCancellationRequested)
                    return;

                if (_pendingLogin?.Client != client)
                    return;

                await FinishLoginWithUserAsync(me).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Helpers.Log(2, "QR login failed: " + ex.Message);
                if (_pendingLogin?.Client == client)
                {
                    _lastCodeDeliveryHint = "QR login failed: " + ex.Message + ". Cancel and try again.";
                    SetPendingAuth(TelegramAuthState.NeedQr);
                    RaiseAuthChanged();
                }
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> ContinueLoginAsync(
            string phone = null,
            string code = null,
            string password = null,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (_pendingLogin?.Client == null)
                return TelegramOperationResult.Fail("No login in progress.", TelegramAuthState.LoggedOut);

            TelegramAuthState stepBefore = _pendingAuthState;
            SetPendingAuth(TelegramAuthState.Connecting);
            try
            {
                switch (stepBefore)
                {
                    case TelegramAuthState.NeedPhone:
                        return await SendCodeExplicitAsync(phone).ConfigureAwait(false);
                    case TelegramAuthState.NeedCode:
                        return await SignInExplicitAsync(code).ConfigureAwait(false);
                    case TelegramAuthState.NeedPassword:
                        if (_pendingLogin?.IsQrLogin == true && _passwordPromptTcs != null)
                        {
                            if (string.IsNullOrEmpty(password))
                            {
                                SetPendingAuth(TelegramAuthState.NeedPassword);
                                return TelegramOperationResult.Fail("2FA password is required.", TelegramAuthState.NeedPassword);
                            }

                            TaskCompletionSource<string> tcs = Interlocked.Exchange(ref _passwordPromptTcs, null);
                            tcs?.TrySetResult(password);
                            SetPendingAuth(TelegramAuthState.Connecting);
                            return TelegramOperationResult.Ok(TelegramAuthState.Connecting, "Checking 2FA…");
                        }

                        return await CheckPasswordExplicitAsync(password).ConfigureAwait(false);
                    default:
                        SetPendingAuth(stepBefore);
                        return TelegramOperationResult.Fail("Unexpected login state: " + stepBefore, stepBefore);
                }
            }
            catch (RpcException ex) when (IsRecoverableLoginError(ex))
            {
                SetPendingAuth(stepBefore);
                return TelegramOperationResult.Fail(DescribeLoginRpcError(ex), stepBefore, _lastCodeDeliveryHint);
            }
            catch (Exception ex)
            {
                SetPendingAuth(stepBefore);
                return TelegramOperationResult.Fail(ex.Message, stepBefore, _lastCodeDeliveryHint);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> ResendVerificationCodeAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (_pendingLogin?.Client == null)
                return TelegramOperationResult.Fail("No login in progress.", TelegramAuthState.LoggedOut);
            if (_pendingAuthState != TelegramAuthState.NeedCode)
                return TelegramOperationResult.Fail("Not waiting for a verification code.", _pendingAuthState);
            if (string.IsNullOrEmpty(_pendingLogin.PhoneCodeHash) || string.IsNullOrEmpty(_pendingLogin.Account?.Phone))
                return TelegramOperationResult.Fail("Missing phone_code_hash — submit the phone number again.", TelegramAuthState.NeedPhone);

            SetPendingAuth(TelegramAuthState.Connecting);
            try
            {
#pragma warning disable CS0618
                Auth_SentCodeBase sentBase = await _pendingLogin.Client.Auth_ResendCode(
                    _pendingLogin.Account.Phone,
                    _pendingLogin.PhoneCodeHash).ConfigureAwait(false);
#pragma warning restore CS0618
                return await ApplySentCodeAsync(sentBase, allowAutoResend: false).ConfigureAwait(false);
            }
            catch (RpcException ex) when (IsRecoverableLoginError(ex))
            {
                SetPendingAuth(TelegramAuthState.NeedCode);
                return TelegramOperationResult.Fail(DescribeLoginRpcError(ex), TelegramAuthState.NeedCode, _lastCodeDeliveryHint);
            }
            catch (Exception ex)
            {
                SetPendingAuth(TelegramAuthState.NeedCode);
                return TelegramOperationResult.Fail(ex.Message, TelegramAuthState.NeedCode, _lastCodeDeliveryHint);
            }
        }

        private async Task<TelegramOperationResult> SendCodeExplicitAsync(string phone)
        {
            string normalized = NormalizePhone(phone);
            if (string.IsNullOrEmpty(normalized))
            {
                SetPendingAuth(TelegramAuthState.NeedPhone);
                return TelegramOperationResult.Fail("Phone number is required (international format, e.g. +15551234567).", TelegramAuthState.NeedPhone);
            }

            LoginContext pending = _pendingLogin;
            pending.Account.Phone = normalized;
            Client client = pending.Client;
            TelegramStoreModel store = pending.Store;

            await client.ConnectAsync().ConfigureAwait(false);

            // Prefer call-based fallbacks when Telegram allows them (App codes are easy to miss
            // on the same phone). Never enable Firebase — we cannot complete SafetyNet.
            var settings = new CodeSettings
            {
                flags = CodeSettings.Flags.allow_flashcall
                    | CodeSettings.Flags.allow_missed_call
                    | CodeSettings.Flags.current_number,
            };
#pragma warning disable CS0618
            Auth_SentCodeBase sentBase;
            try
            {
                sentBase = await client.Auth_SendCode(normalized, store.ApiId, store.ApiHash, settings).ConfigureAwait(false);
            }
            catch (RpcException ex) when (ex.Code == 500 && string.Equals(ex.Message, "AUTH_RESTART", StringComparison.Ordinal))
            {
                sentBase = await client.Auth_SendCode(normalized, store.ApiId, store.ApiHash, settings).ConfigureAwait(false);
            }
#pragma warning restore CS0618

            Helpers.Log(3, "Auth_SendCode returned " + (sentBase?.GetType().Name ?? "null"));
            return await ApplySentCodeAsync(sentBase, allowAutoResend: true).ConfigureAwait(false);
        }

        private async Task<TelegramOperationResult> ApplySentCodeAsync(Auth_SentCodeBase sentBase, bool allowAutoResend = false)
        {
            if (sentBase is Auth_SentCodeSuccess success)
                return await CompleteAuthorizationAsync(success.authorization).ConfigureAwait(false);

            if (sentBase is Auth_SentCodePaymentRequired)
            {
                SetPendingAuth(TelegramAuthState.Error);
                return TelegramOperationResult.Fail("Telegram requires a paid verification for this number (unsupported).", TelegramAuthState.Error);
            }

            if (sentBase is Auth_SentCode { type: Auth_SentCodeTypeSetUpEmailRequired } emailRequired)
            {
                _pendingLogin.PhoneCodeHash = emailRequired.phone_code_hash;
#pragma warning disable CS0618
                Auth_SentCodeBase resentEmail = await _pendingLogin.Client.Auth_ResendCode(
                    _pendingLogin.Account.Phone,
                    _pendingLogin.PhoneCodeHash).ConfigureAwait(false);
#pragma warning restore CS0618
                return await ApplySentCodeAsync(resentEmail, allowAutoResend: false).ConfigureAwait(false);
            }

            if (sentBase is not Auth_SentCode sent)
            {
                SetPendingAuth(TelegramAuthState.Error);
                return TelegramOperationResult.Fail("Unexpected Auth_SendCode result: " + (sentBase?.GetType().Name ?? "null"), TelegramAuthState.Error);
            }

            _pendingLogin.PhoneCodeHash = sent.phone_code_hash;
            _pendingLogin.LastSentCode = sent;
            string typeName = sent.type?.GetType().Name?.Replace("Auth_SentCodeType", string.Empty) ?? "unknown";
            bool hasNextType = sent.flags.HasFlag(Auth_SentCode.Flags.has_next_type);
            Helpers.Log(3, "A verification code has been sent via " + typeName
                + (hasNextType ? (" next=" + sent.next_type) : " next=none")
                + (sent.timeout > 0 ? (" timeout=" + sent.timeout + "s") : string.Empty));

            // App codes often never surface on the same phone. If Telegram offers another method,
            // wait the full API timeout then ResendCode → SMS/call/etc.
            bool shouldAutoResend = allowAutoResend
                && hasNextType
                && (sent.type is Auth_SentCodeTypeApp
                    || sent.type is Auth_SentCodeTypeFirebaseSms);

            HandleSentCode(sent);
            SetPendingAuth(TelegramAuthState.NeedCode);

            if (shouldAutoResend)
            {
                // Telegram rejects ResendCode until timeout elapses — do not cap short.
                int waitSec = sent.timeout > 0 ? Math.Max(1, sent.timeout) : 60;
                waitSec = Math.Min(waitSec, 180);
                _lastCodeDeliveryHint =
                    "Telegram sent an App code for "
                    + (_pendingLogin.Account.Phone ?? string.Empty)
                    + " (often invisible on this phone). Enter it if you have it; otherwise waiting "
                    + waitSec + "s then switching to " + sent.next_type + "…";
                RaiseAuthChanged();
                Helpers.Log(3, "Auto-resend in " + waitSec + "s → " + sent.next_type);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(waitSec)).ConfigureAwait(false);
                    if (_pendingLogin == null || _pendingAuthState != TelegramAuthState.NeedCode)
                        return TelegramOperationResult.Ok(_pendingAuthState, _lastCodeDeliveryHint);
#pragma warning disable CS0618
                    Auth_SentCodeBase resent = await _pendingLogin.Client.Auth_ResendCode(
                        _pendingLogin.Account.Phone,
                        _pendingLogin.PhoneCodeHash).ConfigureAwait(false);
#pragma warning restore CS0618
                    return await ApplySentCodeAsync(resent, allowAutoResend: false).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Helpers.Log(2, "Auto-resend failed: " + ex.Message);
                    _lastCodeDeliveryHint = BuildCodeHint(sent, typeName)
                        + " Auto-switch failed (" + ex.Message + "). Tap Resend.";
                    RaiseAuthChanged();
                    return TelegramOperationResult.Ok(TelegramAuthState.NeedCode, _lastCodeDeliveryHint);
                }
            }

            _lastCodeDeliveryHint = BuildCodeHint(sent, typeName);
            RaiseAuthChanged();
            return TelegramOperationResult.Ok(TelegramAuthState.NeedCode, _lastCodeDeliveryHint);
        }

        private string BuildCodeHint(Auth_SentCode sent, string typeName)
        {
            string phone = _pendingLogin?.Account?.Phone ?? string.Empty;
            string hint = DescribeSentCode(sent);
            hint += " Number: " + phone + ". [SendCode OK: " + typeName + "]";
            if (sent.flags.HasFlag(Auth_SentCode.Flags.has_next_type))
                hint += " Tap Resend for " + sent.next_type + ".";
            else if (sent.type is Auth_SentCodeTypeApp)
            {
                hint += " Official Telegram must already be logged into THIS exact number"
                    + " (another phone/tablet/desktop is best). On this phone check the notification shade"
                    + " and the service chat named “Telegram”. Custom clients (X/Plus/Neko) often do not show App codes.";
            }
            return hint;
        }

        private async Task<TelegramOperationResult> SignInExplicitAsync(string code)
        {
            string trimmed = code?.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                SetPendingAuth(TelegramAuthState.NeedCode);
                return TelegramOperationResult.Fail("Verification code is required.", TelegramAuthState.NeedCode, _lastCodeDeliveryHint);
            }

            LoginContext pending = _pendingLogin;
            if (string.IsNullOrEmpty(pending.PhoneCodeHash) || string.IsNullOrEmpty(pending.Account?.Phone))
            {
                SetPendingAuth(TelegramAuthState.NeedPhone);
                return TelegramOperationResult.Fail("Login session incomplete — enter the phone number again.", TelegramAuthState.NeedPhone);
            }

#pragma warning disable CS0618
            try
            {
                Auth_AuthorizationBase authorization = await pending.Client.Auth_SignIn(
                    pending.Account.Phone,
                    pending.PhoneCodeHash,
                    trimmed).ConfigureAwait(false);
                return await CompleteAuthorizationAsync(authorization).ConfigureAwait(false);
            }
            catch (RpcException ex) when (ex.Code == 401 && string.Equals(ex.Message, "SESSION_PASSWORD_NEEDED", StringComparison.Ordinal))
            {
                SetPendingAuth(TelegramAuthState.NeedPassword);
                return TelegramOperationResult.Ok(TelegramAuthState.NeedPassword);
            }
            catch (RpcException ex) when (ex.Code == 400 && string.Equals(ex.Message, "PHONE_NUMBER_UNOCCUPIED", StringComparison.Ordinal))
            {
                Auth_AuthorizationBase authorization = await pending.Client.Auth_SignUp(
                    pending.Account.Phone,
                    pending.PhoneCodeHash,
                    "aNote",
                    string.Empty).ConfigureAwait(false);
                return await CompleteAuthorizationAsync(authorization).ConfigureAwait(false);
            }
#pragma warning restore CS0618
        }

        private async Task<TelegramOperationResult> CheckPasswordExplicitAsync(string password)
        {
            if (string.IsNullOrEmpty(password))
            {
                SetPendingAuth(TelegramAuthState.NeedPassword);
                return TelegramOperationResult.Fail("Password is required.", TelegramAuthState.NeedPassword);
            }

            Client client = _pendingLogin.Client;
            Account_Password accountPassword = await client.Account_GetPassword().ConfigureAwait(false);
            InputCheckPasswordSRP check = await Client.InputCheckPassword(accountPassword, password).ConfigureAwait(false);
#pragma warning disable CS0618
            Auth_AuthorizationBase authorization = await client.Auth_CheckPassword(check).ConfigureAwait(false);
#pragma warning restore CS0618
            return await CompleteAuthorizationAsync(authorization).ConfigureAwait(false);
        }

        private async Task<TelegramOperationResult> CompleteAuthorizationAsync(Auth_AuthorizationBase authorization)
        {
            if (authorization is Auth_AuthorizationSignUpRequired)
            {
                LoginContext pending = _pendingLogin;
#pragma warning disable CS0618
                authorization = await pending.Client.Auth_SignUp(
                    pending.Account.Phone,
                    pending.PhoneCodeHash,
                    "aNote",
                    string.Empty).ConfigureAwait(false);
#pragma warning restore CS0618
            }

            User me = _pendingLogin.Client.LoginAlreadyDone(authorization);
            return await FinishLoginWithUserAsync(me).ConfigureAwait(false);
        }

        private async Task<TelegramOperationResult> FinishLoginWithUserAsync(User me)
        {
            LoginContext pending = _pendingLogin;
            if (pending?.Client == null)
                return TelegramOperationResult.Fail("Login context lost.", TelegramAuthState.Error);

            ApplyUserToAccount(pending.Account, me);
            var store = LoadStore();
            store.ApiId = pending.Store.ApiId;
            store.ApiHash = pending.Store.ApiHash;

            // Re-login after a dead session should refresh the existing account, not duplicate it.
            TelegramAccountModel existing = store.Accounts.FirstOrDefault(a =>
                (me.id != 0 && a.UserId == me.id)
                || (!string.IsNullOrWhiteSpace(pending.Account.Phone)
                    && PhonesEqual(a.Phone, pending.Account.Phone)));
            if (existing != null)
            {
                string oldSessionFile = existing.SessionFileName;
                existing.Phone = pending.Account.Phone;
                existing.DisplayName = pending.Account.DisplayName;
                existing.Username = pending.Account.Username;
                existing.UserId = pending.Account.UserId;
                existing.SessionFileName = pending.Account.SessionFileName;
                pending.Account.Id = existing.Id;
                TryDeleteSessionFile(oldSessionFile, keepFileName: existing.SessionFileName);
            }
            else if (store.Accounts.All(a => !string.Equals(a.Id, pending.Account.Id, StringComparison.Ordinal)))
            {
                store.Accounts.Add(pending.Account);
            }

            store.ActiveAccountId = pending.Account.Id;
            SaveStore(store);

            try
            {
                pending.Client.OnOther -= OnPendingLoginOther;
            }
            catch (Exception)
            {
            }

            var runtime = new AccountRuntime
            {
                AccountId = pending.Account.Id,
                Account = pending.Account,
                Client = pending.Client,
                AuthState = TelegramAuthState.Ready,
            };
            _runtimes[pending.Account.Id] = runtime;
            ActiveSessionAccountIds[pending.Account.Id] = 0;
            _pendingLogin = null;
            _lastCodeDeliveryHint = string.Empty;
            _lastQrLoginUrl = string.Empty;
            CancellationTokenSource doneQr = Interlocked.Exchange(ref _qrLoginCts, null);
            doneQr?.Dispose();

            AttachUpdateManager(runtime);
            await AssertOfflineAsync(runtime.Client).ConfigureAwait(false);
            StartOfflineTimer(runtime);

            SetPendingAuth(TelegramAuthState.LoggedOut);
            RaiseAuthChanged();
            await RefreshChatsAsync(runtime.AccountId).ConfigureAwait(false);
            return TelegramOperationResult.Ok(TelegramAuthState.Ready);
        }

        /// <inheritdoc/>
        public async Task CancelLoginAsync()
        {
            CancellationTokenSource qrCts = Interlocked.Exchange(ref _qrLoginCts, null);
            try
            {
                qrCts?.Cancel();
            }
            catch (Exception)
            {
            }
            qrCts?.Dispose();

            TaskCompletionSource<string> pwdTcs = Interlocked.Exchange(ref _passwordPromptTcs, null);
            pwdTcs?.TrySetCanceled();

            LoginContext pending = Interlocked.Exchange(ref _pendingLogin, null);
            if (pending?.Client != null)
            {
                try
                {
                    pending.Client.OnOther -= OnPendingLoginOther;
                    await pending.Client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
            _lastCodeDeliveryHint = string.Empty;
            _lastQrLoginUrl = string.Empty;
            SetPendingAuth(TelegramAuthState.LoggedOut);
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> ConnectAccountAsync(string accountId, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (string.IsNullOrEmpty(accountId))
                return TelegramOperationResult.Fail("Account id is required.");

            // Single-flight: overlapping resume/refresh must not stack hung connects.
            await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await ConnectAccountCoreAsync(accountId, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _connectGate.Release();
            }
        }

        private async Task<TelegramOperationResult> ConnectAccountCoreAsync(
            string accountId,
            CancellationToken cancellationToken)
        {
            var store = LoadStore();
            var account = store.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (account == null)
                return TelegramOperationResult.Fail("Account not found.");
            if (store.ApiId <= 0 || string.IsNullOrWhiteSpace(store.ApiHash))
                return TelegramOperationResult.Fail("API credentials are required.", TelegramAuthState.NeedApiCredentials);

            // After long screen-off / VPN flaps the socket can die while AuthState stays Ready.
            // Reuse only a live connection; otherwise tear down and resume the session.
            if (IsLiveConnected(accountId))
                return TelegramOperationResult.Ok(TelegramAuthState.Ready);

            if (_internetStateService != null && !_internetStateService.IsInternetConnected())
            {
                return TelegramOperationResult.Fail(
                    "No internet connection. Tap Refresh when you are back online.",
                    TelegramAuthState.Error);
            }

            await DisconnectAccountAsync(accountId).ConfigureAwait(false);
            EnsureDirectories();

            Client client;
            try
            {
                client = CreateClient(store, account);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, TelegramAuthState.Error);
            }

            var runtime = new AccountRuntime
            {
                AccountId = accountId,
                Account = account,
                Client = client,
                AuthState = TelegramAuthState.Connecting,
            };
            _runtimes[accountId] = runtime;
            ActiveSessionAccountIds[accountId] = 0;
            RaiseAuthChanged();

            try
            {
                EnsureCompatibleLogging();
                await WithTimeout(
                    client.ConnectAsync(),
                    ConnectTimeout,
                    "Telegram connect timed out. Check network/VPN and tap Refresh.",
                    cancellationToken).ConfigureAwait(false);

                // Session files can keep DC auth keys while UserId==0 (common after earlier
                // Console.ReadLine crashes). LoginUserIfNeeded would Auth_SendCode then ask for
                // verification_code → DefaultConfig → Console.ReadLine → Arg_PlatformNotSupported.
                if (client.UserId == 0)
                {
                    await DisconnectAccountAsync(accountId).ConfigureAwait(false);
                    string phone = string.IsNullOrWhiteSpace(account.Phone) ? "this account" : account.Phone;
                    return TelegramOperationResult.Fail(
                        "Telegram session expired for " + phone + ". Use Telegram menu → Log in again.",
                        TelegramAuthState.LoggedOut);
                }

                // Do not auto-logout + re-send codes on mismatch; surface the error instead.
                User me = await WithTimeout(
                    client.LoginUserIfNeeded(reloginOnFailedResume: false),
                    ConnectTimeout,
                    "Telegram connect timed out. Check network/VPN and tap Refresh.",
                    cancellationToken).ConfigureAwait(false);

                ApplyUserToAccount(account, me);
                SaveStore(store);

                AttachUpdateManager(runtime);
                client.OnOther += (obj) => OnRuntimeOther(runtime, obj);
                await AssertOfflineAsync(client).ConfigureAwait(false);
                StartOfflineTimer(runtime);

                runtime.AuthState = TelegramAuthState.Ready;
                RaiseAuthChanged();
                // Use core refresh — public RefreshChatsAsync would call EnsureConnected and recurse.
                await RefreshChatsCoreAsync(runtime, cancellationToken).ConfigureAwait(false);
                return TelegramOperationResult.Ok(TelegramAuthState.Ready);
            }
            catch (Exception ex)
            {
                // Dispose the client so abandoned MTProto work cannot keep the process busy.
                await DisconnectAccountAsync(accountId).ConfigureAwait(false);
                AnoteFileLog.Error("Tg", "ConnectAccount failed", ex);
                return TelegramOperationResult.Fail(
                    DescribeConnectionFailure(ex),
                    TelegramAuthState.Error);
            }
        }

        private static string DescribeConnectionFailure(Exception ex)
        {
            if (ex is TimeoutException)
                return ex.Message;
            if (ex is IOException)
                return "Network error. Tap Refresh when the connection is stable.";
            if (IsPlatformLoggerException(ex) || IsConsolePromptException(ex))
                return "Telegram needs an interactive login on this device. Use Telegram menu → Log in.";
            string msg = ex?.Message ?? "Connect failed";
            if (string.Equals(msg, "Arg_PlatformNotSupported", StringComparison.Ordinal)
                || msg.IndexOf("Arg_PlatformNotSupported", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Telegram needs an interactive login on this device. Use Telegram menu → Log in.";
            if (msg.IndexOf("verification_code", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("Interactive Telegram login", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Telegram session expired. Use Telegram menu → Log in again.";
            if (IsLikelyDeadConnectionMessage(msg))
                return "Telegram unreachable right now. Tap Refresh to retry.";
            return msg;
        }

        private static bool IsConsolePromptException(Exception ex)
        {
            // WTelegram DefaultConfig asks Console.ReadLine for verification_code/password.
            for (Exception cur = ex; cur != null; cur = cur.InnerException)
            {
                string typeName = cur.GetType().FullName ?? string.Empty;
                if (typeName.IndexOf("Console", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                string stack = cur.StackTrace ?? string.Empty;
                if (stack.IndexOf("AskConfig", StringComparison.OrdinalIgnoreCase) >= 0
                    || stack.IndexOf("Console.ReadLine", StringComparison.OrdinalIgnoreCase) >= 0
                    || stack.IndexOf("Console.Write", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static bool IsLikelyDeadConnectionMessage(string msg)
        {
            if (string.IsNullOrEmpty(msg))
                return false;
            return msg.IndexOf("connect", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("socket", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("transport", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("reactor", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("unreachable", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Ensures the account client is connected. Reconnects when the MTProto socket died
        /// (common after long screen-off or VPN changes) while AuthState still looked Ready.
        /// </summary>
        private async Task<TelegramOperationResult> EnsureConnectedAsync(
            string accountId,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(accountId))
            {
                accountId = LoadStore().ActiveAccountId;
                if (string.IsNullOrEmpty(accountId))
                    return TelegramOperationResult.Fail("No active account.", TelegramAuthState.LoggedOut);
            }

            if (IsLiveConnected(accountId))
                return TelegramOperationResult.Ok(TelegramAuthState.Ready);

            return await ConnectAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        }

        private Task OnRuntimeOther(AccountRuntime runtime, IObject obj)
        {
            try
            {
                // WTelegram reports reactor/socket failures here; force a clean reconnect next time.
                if (obj != null && string.Equals(obj.GetType().Name, "ReactorError", StringComparison.Ordinal))
                {
                    runtime.AuthState = TelegramAuthState.Error;
                    RaiseAuthChanged();
                }
            }
            catch (Exception)
            {
            }
            return Task.CompletedTask;
        }


        /// <inheritdoc/>
        public async Task<int> CheckBackgroundUpdatesAsync(CancellationToken cancellationToken = default)
        {
            if (_disposed)
                return 0;

            if (_internetStateService != null && !_internetStateService.IsInternetConnected())
                return 0;

            TelegramStoreModel store = LoadStore();
            if (store == null || store.ApiId <= 0 || string.IsNullOrWhiteSpace(store.ApiHash) || store.Accounts.Count == 0)
                return 0;

            int totalNotifications = 0;
            foreach (TelegramAccountModel account in store.Accounts.ToList())
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                if (account == null || string.IsNullOrEmpty(account.Id))
                    continue;
                // Skip accounts already connected in the foreground app (they receive live updates).
                if (IsLiveConnected(account.Id) || !ActiveSessionAccountIds.TryAdd(account.Id, 0))
                    continue;

                AccountRuntime runtime = null;
                try
                {
                    await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        EnsureDirectories();
                        Client client = CreateClient(store, account);
                        runtime = new AccountRuntime
                        {
                            AccountId = account.Id,
                            Account = account,
                            Client = client,
                            AuthState = TelegramAuthState.Connecting,
                            IsBackgroundCheck = true,
                        };
                        _runtimes[account.Id] = runtime;

                        EnsureCompatibleLogging();
                        await WithTimeout(
                            client.ConnectAsync(),
                            ConnectTimeout,
                            "Telegram background connect timed out.",
                            cancellationToken).ConfigureAwait(false);

                        if (client.UserId == 0)
                            continue;

                        await WithTimeout(
                            client.LoginUserIfNeeded(reloginOnFailedResume: false),
                            ConnectTimeout,
                            "Telegram background login resume timed out.",
                            cancellationToken).ConfigureAwait(false);

                        runtime.AuthState = TelegramAuthState.Ready;
                        // Load dialogs first so mute flags and titles are known before replaying updates.
                        await RefreshChatsCoreOnceAsync(runtime, cancellationToken).ConfigureAwait(false);
                        AttachUpdateManager(runtime);
                        await AssertOfflineAsync(client).ConfigureAwait(false);
                    }
                    finally
                    {
                        _connectGate.Release();
                    }

                    // Give WTelegram UpdateManager a brief window to catch up and emit missed updates.
                    await Task.Delay(BackgroundUpdateDrainDelay, cancellationToken).ConfigureAwait(false);
                    totalNotifications += Volatile.Read(ref runtime.BackgroundNotificationsPosted);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Warn("Tg", "Background update check failed for " + account.Id + ": " + ex.Message);
                }
                finally
                {
                    if (runtime != null)
                        await DisconnectAccountAsync(account.Id).ConfigureAwait(false);
                    else
                        ActiveSessionAccountIds.TryRemove(account.Id, out _);
                }
            }

            return totalNotifications;
        }

        /// <inheritdoc/>
        public async Task DisconnectAccountAsync(string accountId)
        {
            if (string.IsNullOrEmpty(accountId))
                return;

            if (!_runtimes.TryRemove(accountId, out AccountRuntime runtime))
                return;

            ActiveSessionAccountIds.TryRemove(accountId, out _);
            StopOfflineTimer(runtime);
            runtime.AuthState = TelegramAuthState.LoggedOut;
            if (runtime.Client != null)
            {
                try
                {
                    await runtime.Client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
            RaiseAuthChanged();
            RaiseChatsChanged();
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> ReconnectAfterProxyChangeAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            await CancelLoginAsync().ConfigureAwait(false);

            TelegramStoreModel store = LoadStore();
            List<string> connectedIds = _runtimes.Keys.ToList();
            foreach (string id in connectedIds)
                await DisconnectAccountAsync(id).ConfigureAwait(false);

            string activeId = store.ActiveAccountId;
            if (string.IsNullOrEmpty(activeId) && store.Accounts.Count > 0)
                activeId = store.Accounts[0].Id;

            if (string.IsNullOrEmpty(activeId))
                return TelegramOperationResult.Ok(TelegramAuthState.LoggedOut);

            return await ConnectAccountAsync(activeId, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> SwitchActiveAccountAsync(string accountId)
        {
            var store = LoadStore();
            if (!string.IsNullOrEmpty(accountId) && store.Accounts.All(a => !string.Equals(a.Id, accountId, StringComparison.Ordinal)))
                return TelegramOperationResult.Fail("Account not found.");

            store.ActiveAccountId = accountId ?? string.Empty;
            SaveStore(store);
            RaiseAuthChanged();
            RaiseChatsChanged();

            if (!string.IsNullOrEmpty(accountId) && !_runtimes.ContainsKey(accountId))
                return await ConnectAccountAsync(accountId).ConfigureAwait(false);

            return TelegramOperationResult.Ok(GetAuthState(accountId));
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> RemoveAccountAsync(string accountId)
        {
            if (string.IsNullOrEmpty(accountId))
                return TelegramOperationResult.Fail("Account id is required.");

            await DisconnectAccountAsync(accountId).ConfigureAwait(false);

            var store = LoadStore();
            var account = store.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (account != null)
            {
                store.Accounts.Remove(account);
                if (string.Equals(store.ActiveAccountId, accountId, StringComparison.Ordinal))
                    store.ActiveAccountId = store.Accounts.FirstOrDefault()?.Id ?? string.Empty;
                SaveStore(store);

                try
                {
                    string sessionPath = GetSessionPath(account);
                    if (File.Exists(sessionPath))
                        File.Delete(sessionPath);
                }
                catch (Exception)
                {
                }
            }

            RaiseAuthChanged();
            RaiseChatsChanged();
            return TelegramOperationResult.Ok(GetAuthState(store.ActiveAccountId));
        }


        // ---- login helpers ----

        private Client CreateClient(TelegramStoreModel store, TelegramAccountModel account)
        {
            EnsureCompatibleLogging();
            string sessionPath = GetSessionPath(account);
            Directory.CreateDirectory(Path.GetDirectoryName(sessionPath) ?? GetSessionsDirectory());

            bool resumeExistingSession = File.Exists(sessionPath) && new FileInfo(sessionPath).Length > 16;
            // Present as a desktop client so Telegram prefers in-app / SMS codes over
            // Android Firebase SMS (which third-party apps cannot receive without SafetyNet).
            // Do NOT force my.telegram.org "MTProto server address" — WTelegram already picks
            // the right DC (logs show "2>" = DC2, which is 149.154.167.50). Forcing a DC
            // breaks automatic migration when the account lives on another DC.
            string Config(string what) => what switch
            {
                "api_id" => store.ApiId.ToString(),
                "api_hash" => store.ApiHash,
                "session_pathname" => sessionPath,
                "device_model" => "Desktop",
                "system_version" => "Windows 10",
                "app_version" => "4.2.4 x64",
                "system_lang_code" => CultureLang(),
                "lang_code" => CultureLang(),
                // Prefer explicit user_id when known; -1 trusts an already-authorized session.
                "user_id" => account.UserId > 0
                    ? account.UserId.ToString(CultureInfo.InvariantCulture)
                    : (resumeExistingSession ? "-1" : null),
                "phone_number" => account.Phone,
                // Decline Firebase attestation — we cannot complete SafetyNet here.
                "firebase" => null,
                // NEVER return null for these — WTelegram DefaultConfig calls Console.ReadLine
                // which throws Arg_PlatformNotSupported on Android and also spams login codes.
                "verification_code" => throw new InvalidOperationException(
                    "Interactive Telegram login required (verification_code). Use the login UI."),
                "email_verification_code" => throw new InvalidOperationException(
                    "Interactive Telegram login required (email_verification_code). Use the login UI."),
                "password" => WaitForPasswordConfig(),
                _ => null,
            };

            Client client;
            try
            {
                client = new Client(Config);
            }
            catch (Exception ex) when (IsPlatformLoggerException(ex))
            {
                // Default logger may have been restored; reinstall and retry once.
                EnsureCompatibleLogging();
                client = new Client(Config);
            }

            // Must be set before Connect / LoginUserIfNeeded so all MTProto DCs use the proxy.
            string mtProxyUrl = store.BuildMtProxyUrl();
            if (!string.IsNullOrEmpty(mtProxyUrl))
                client.MTProxyUrl = mtProxyUrl;
            return client;
        }

        private static bool IsPlatformLoggerException(Exception ex)
        {
            for (Exception cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is PlatformNotSupportedException)
                    return true;
                string msg = cur.Message ?? string.Empty;
                if (msg.IndexOf("Arg_PlatformNotSupported", StringComparison.OrdinalIgnoreCase) >= 0
                    || msg.IndexOf("Operation is not supported on this platform", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private string WaitForPasswordConfig()
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _passwordPromptTcs = tcs;
            _lastCodeDeliveryHint = "This account has two-step verification. Enter your 2FA password.";
            SetPendingAuth(TelegramAuthState.NeedPassword);
            RaiseAuthChanged();
            try
            {
                return tcs.Task.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return string.Empty;
            }
        }


        private Task OnPendingLoginOther(IObject obj)
        {
            try
            {
                if (obj is Auth_SentCode sent)
                    HandleSentCode(sent);
            }
            catch (Exception)
            {
            }
            return Task.CompletedTask;
        }

        private void OnWTelegramLog(int level, string message)
        {
            if (string.IsNullOrEmpty(message))
                return;

            // WTelegram: "A verification code has been sent via App" / "Sms" / …
            const string marker = "verification code has been sent via ";
            int idx = message.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return;

            string via = message.Substring(idx + marker.Length).Trim();
            bool viaApp = via.IndexOf("App", StringComparison.OrdinalIgnoreCase) >= 0;
            _lastCodeDeliveryHint = viaApp
                ? "Telegram says code was sent via the official app. Keep aNote open on this screen. On another device (or briefly check Telegram notifications / “Telegram” chat), copy the login code, then type it here. Leaving aNote can drop the login UI."
                : "Code sent via " + via + ". Stay on this screen and enter it, or tap Resend / other method.";
            RaiseAuthChanged();
        }

        private void HandleSentCode(Auth_SentCode sent)
        {
            _lastCodeDeliveryHint = DescribeSentCode(sent);
            RaiseAuthChanged();
        }

        private static string DescribeSentCode(Auth_SentCode sent)
        {
            if (sent?.type == null)
            {
                return "Stay on this screen. Check the official Telegram app (notifications or “Telegram” chat) for a login code.";
            }

            Auth_SentCodeType type = sent.type;
            string primary;
            if (type is Auth_SentCodeTypeApp)
            {
                primary = "Telegram sent an in-app code (not SMS — third-party apps cannot get SMS since 2023). "
                    + "Open official Telegram on a device already logged into this number → “Telegram” service chat / login notification. "
                    + "Or cancel and use Login with QR instead.";
            }
            else if (type is Auth_SentCodeTypeFirebaseSms)
                primary = "Telegram requested Firebase SMS (not supported in aNote). Tap Resend / other method.";
            else if (type is Auth_SentCodeTypeFragmentSms)
                primary = "Code sent via Fragment SMS.";
            else if (type is Auth_SentCodeTypeEmailCode email)
                primary = "Code sent to email " + (email.email_pattern ?? string.Empty) + ".";
            else if (type is Auth_SentCodeTypeSetUpEmailRequired)
                primary = "Telegram requires email setup for this number.";
            else if (type is Auth_SentCodeTypeMissedCall)
                primary = "Missed call: the code is the last digits of the caller number.";
            else if (type is Auth_SentCodeTypeFlashCall)
                primary = "Flash call: the code is in the caller number pattern.";
            else if (type is Auth_SentCodeTypeCall)
                primary = "Telegram will call you and dictate the code.";
            else if (type is Auth_SentCodeTypeSms || type is Auth_SentCodeTypeSmsWord || type is Auth_SentCodeTypeSmsPhrase)
                primary = "Code sent by SMS to your phone number.";
            else
                primary = "Code sent via " + type.GetType().Name.Replace("Auth_SentCodeType", string.Empty) + ".";

            if (sent.flags.HasFlag(Auth_SentCode.Flags.has_next_type))
                primary += " Next method available: " + sent.next_type + " (Resend).";

            return primary;
        }

        private static string NormalizePhone(string phone)
        {
            if (string.IsNullOrWhiteSpace(phone))
                return null;

            string trimmed = phone.Trim().Replace(" ", string.Empty).Replace("-", string.Empty);
            if (trimmed.StartsWith("00", StringComparison.Ordinal))
                trimmed = "+" + trimmed.Substring(2);
            return trimmed;
        }

        private static bool IsRecoverableLoginError(RpcException ex)
        {
            if (ex == null)
                return false;
            string msg = ex.Message ?? string.Empty;
            return msg.IndexOf("PHONE_CODE", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("PHONE_NUMBER", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("CODE_INVALID", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("CODE_EMPTY", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("CODE_EXPIRED", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("FLOOD", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("PASSWORD", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string DescribeLoginRpcError(RpcException ex)
        {
            string msg = ex?.Message ?? "Login error";
            if (msg.IndexOf("PHONE_CODE_INVALID", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Wrong verification code. Open the official Telegram app — the code is usually delivered there, not by SMS/mail.";
            if (msg.IndexOf("PHONE_CODE_EXPIRED", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Code expired. Tap Resend to get a new one.";
            if (msg.IndexOf("PHONE_NUMBER_INVALID", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Invalid phone number. Use international format, e.g. +15551234567.";
            if (msg.IndexOf("FLOOD", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Too many attempts. Wait a few minutes and try again.";
            return msg;
        }

        private static string CultureLang()
        {
            try
            {
                return System.Globalization.CultureInfo.CurrentUICulture?.TwoLetterISOLanguageName ?? "en";
            }
            catch
            {
                return "en";
            }
        }


        private static void ApplyUserToAccount(TelegramAccountModel account, User me)
        {
            if (account == null || me == null)
                return;
            account.UserId = me.id;
            account.DisplayName = FormatUserName(me);
            account.Username = me.MainUsername ?? me.username ?? string.Empty;
            if (!string.IsNullOrEmpty(me.phone))
                account.Phone = me.phone.StartsWith("+", StringComparison.Ordinal) ? me.phone : "+" + me.phone;
            if (string.IsNullOrEmpty(account.SessionFileName))
                account.SessionFileName = accountSessionFileName(account.Id);
        }

        private static string accountSessionFileName(string accountId) => accountId + ".session";

        private static bool PhonesEqual(string left, string right)
        {
            string a = DigitsOnly(left);
            string b = DigitsOnly(right);
            return a.Length > 0 && string.Equals(a, b, StringComparison.Ordinal);
        }

        private static string DigitsOnly(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                if (char.IsDigit(c))
                    sb.Append(c);
            }
            return sb.ToString();
        }

        private void TryDeleteSessionFile(string fileName, string keepFileName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(fileName)
                    || string.Equals(fileName, keepFileName, StringComparison.OrdinalIgnoreCase))
                    return;
                string path = Path.Combine(GetSessionsDirectory(), fileName);
                if (File.Exists(path))
                    File.Delete(path);
                string legacy = Path.Combine(GetLegacyExternalSessionsDirectory(), fileName);
                if (File.Exists(legacy))
                    File.Delete(legacy);
            }
            catch (Exception)
            {
            }
        }


        private string GetCacheDirectory() => Path.Combine(GetExternalTgRoot(), "cache");

        /// <summary>
        /// App-private sessions directory (next to the XML store). External /sdcard sessions are
        /// migrated here — exclusive FileShare locks and MediaProvider on shared storage corrupted
        /// resumes and triggered fresh login codes.
        /// </summary>
        private string GetSessionsDirectory() => Path.Combine(GetStoreDirectory(), "sessions");

        private string GetLegacyExternalSessionsDirectory() =>
            Path.Combine(GetExternalTgRoot(), "cache", "sessions");

        private string GetSessionPath(TelegramAccountModel account)
        {
            string fileName = string.IsNullOrWhiteSpace(account.SessionFileName)
                ? accountSessionFileName(account.Id)
                : account.SessionFileName;
            string privatePath = Path.Combine(GetSessionsDirectory(), fileName);
            TryMigrateSessionFile(fileName, privatePath);
            return privatePath;
        }

        private void TryMigrateSessionFile(string fileName, string privatePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(fileName) || File.Exists(privatePath))
                    return;

                Directory.CreateDirectory(GetSessionsDirectory());
                foreach (string legacyDir in new[]
                         {
                             GetLegacyExternalSessionsDirectory(),
                             Path.Combine("/sdcard", "abro", "tg", "cache", "sessions"),
                             Path.Combine("/storage", "emulated", "0", "abro", "tg", "cache", "sessions"),
                             Path.Combine("/sdcard", "anote", "tg", "cache", "sessions"),
                         })
                {
                    string legacy = Path.Combine(legacyDir, fileName);
                    if (!File.Exists(legacy))
                        continue;
                    File.Copy(legacy, privatePath, overwrite: false);
                    if (File.Exists(privatePath) && FilesEqual(privatePath, legacy))
                    {
                        try
                        {
                            File.Delete(legacy);
                        }
                        catch (Exception)
                        {
                        }
                    }
                    return;
                }
            }
            catch (Exception)
            {
            }
        }

        private static bool FilesEqual(string leftPath, string rightPath)
        {
            try
            {
                byte[] left = File.ReadAllBytes(leftPath);
                byte[] right = File.ReadAllBytes(rightPath);
                if (left.Length != right.Length)
                    return false;
                for (int i = 0; i < left.Length; i++)
                {
                    if (left[i] != right[i])
                        return false;
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

    }
}
