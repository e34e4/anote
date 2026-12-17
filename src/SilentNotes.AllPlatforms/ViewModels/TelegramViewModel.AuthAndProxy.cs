// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;


namespace SilentNotes.ViewModels
{
    public partial class TelegramViewModel
    {
        public async Task SwitchAccountAsync(string accountId)
        {
            if (string.IsNullOrEmpty(accountId) || _telegramService == null)
                return;

            IsAccountsMenuOpen = false;
            CloseChat();
            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                TelegramOperationResult switchResult = await _telegramService.SwitchActiveAccountAsync(accountId);
                if (!switchResult.Success)
                {
                    StatusMessage = switchResult.ErrorMessage ?? "Switch failed";
                    return;
                }

                _store = _telegramService.LoadStore();
                await ConnectAndLoadAsync(accountId);
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        public async Task RemoveAccountAsync(string accountId)
        {
            if (string.IsNullOrEmpty(accountId) || _telegramService == null)
                return;

            IsBusy = true;
            try
            {
                await _telegramService.RemoveAccountAsync(accountId);
                _store = _telegramService.LoadStore();
                CloseChat();
                _chats.Clear();
                if (_store.Accounts.Count > 0)
                {
                    string next = _store.ActiveAccountId;
                    if (string.IsNullOrEmpty(next))
                        next = _store.Accounts[0].Id;
                    await ConnectAndLoadAsync(next);
                }
                else
                {
                    AuthState = TelegramAuthState.LoggedOut;
                }
            }
            finally
            {
                IsBusy = false;
                IsAccountsMenuOpen = false;
                NotifyChanged();
            }
        }


        public void OpenOfficialTelegram()
        {
            if (AuthState == TelegramAuthState.NeedQr)
                _telegramService?.OpenOfficialTelegramDevices();
            else
                _telegramService?.OpenOfficialTelegramApp();
        }


        private async Task SaveApiCredentialsAsync()
        {
            if (_telegramService == null)
                return;

            if (!int.TryParse((_apiIdText ?? string.Empty).Trim(), out int apiId) || apiId <= 0)
            {
                StatusMessage = _languageService?["tg_api_id_invalid"] ?? "Enter a valid api_id from my.telegram.org";
                NotifyChanged();
                return;
            }

            if (string.IsNullOrWhiteSpace(_apiHash))
            {
                StatusMessage = _languageService?["tg_api_hash_required"] ?? "Enter api_hash from my.telegram.org";
                NotifyChanged();
                return;
            }

            _store.ApiId = apiId;
            _store.ApiHash = _apiHash.Trim();
            if (!_telegramService.SaveStore(_store))
            {
                StatusMessage = "Failed to save API credentials";
                NotifyChanged();
                return;
            }

            _store = _telegramService.LoadStore();
            IsApiSetupOpen = false;
            StatusMessage = string.Empty;
            AuthState = HasAccounts ? TelegramAuthState.Ready : TelegramAuthState.LoggedOut;
            NotifyChanged();
        }

        private void LoadProxyFieldsFromStore()
        {
            if (_store == null)
            {
                _proxyName = string.Empty;
                _proxyServer = string.Empty;
                _proxyPortText = string.Empty;
                _proxySecret = string.Empty;
                _proxyEnabled = false;
                return;
            }

            _proxyName = _store.MtProxyName ?? string.Empty;
            _proxyServer = _store.MtProxyServer ?? string.Empty;
            _proxyPortText = _store.MtProxyPort > 0 ? _store.MtProxyPort.ToString() : string.Empty;
            _proxySecret = _store.MtProxySecret ?? string.Empty;
            _proxyEnabled = _store.MtProxyEnabled;
        }

        private async Task SaveProxyAsync()
        {
            if (_telegramService == null)
                return;

            string server = (_proxyServer ?? string.Empty).Trim();
            string secret = (_proxySecret ?? string.Empty).Trim();
            string name = (_proxyName ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(server))
            {
                StatusMessage = _languageService?["tg_proxy_server_required"] ?? "Enter the MTProto proxy server host or IP.";
                NotifyChanged();
                return;
            }

            if (!int.TryParse((_proxyPortText ?? string.Empty).Trim(), out int port) || port <= 0 || port > 65535)
            {
                StatusMessage = _languageService?["tg_proxy_port_invalid"] ?? "Enter a valid port (1–65535).";
                NotifyChanged();
                return;
            }

            if (string.IsNullOrWhiteSpace(secret))
            {
                StatusMessage = _languageService?["tg_proxy_secret_required"] ?? "Enter the MTProto proxy secret.";
                NotifyChanged();
                return;
            }

            bool wasEnabled = _store.MtProxyEnabled && _store.HasMtProxyConfig;
            _store.MtProxyName = name;
            _store.MtProxyServer = server;
            _store.MtProxyPort = port;
            _store.MtProxySecret = secret;
            _store.MtProxyEnabled = _proxyEnabled;
            // Enabling with incomplete fields is blocked above; if toggled on, keep it on after save.
            if (_proxyEnabled && !_store.HasMtProxyConfig)
                _store.MtProxyEnabled = false;

            if (!_telegramService.SaveStore(_store))
            {
                StatusMessage = _languageService?["tg_proxy_save_failed"] ?? "Failed to save proxy settings.";
                NotifyChanged();
                return;
            }

            _store = _telegramService.LoadStore();
            LoadProxyFieldsFromStore();
            IsProxySetupOpen = false;
            StatusMessage = string.Empty;

            bool nowEnabled = _store.MtProxyEnabled && _store.HasMtProxyConfig;
            if (HasAccounts && (wasEnabled || nowEnabled))
                await ReconnectForProxyAsync().ConfigureAwait(true);
            else
                NotifyChanged();
        }

        private async Task ToggleProxyAsync()
        {
            if (_telegramService == null)
                return;

            _store = _telegramService.LoadStore() ?? _store;
            LoadProxyFieldsFromStore();

            if (!_store.HasMtProxyConfig)
            {
                IsAccountsMenuOpen = false;
                IsProxySetupOpen = true;
                StatusMessage = _languageService?["tg_proxy_configure_first"] ?? "Configure an MTProto proxy first.";
                NotifyChanged();
                return;
            }

            bool enable = !_store.MtProxyEnabled;
            _store.MtProxyEnabled = enable;
            _proxyEnabled = enable;

            if (!_telegramService.SaveStore(_store))
            {
                StatusMessage = _languageService?["tg_proxy_save_failed"] ?? "Failed to save proxy settings.";
                NotifyChanged();
                return;
            }

            _store = _telegramService.LoadStore();
            LoadProxyFieldsFromStore();
            StatusMessage = enable
                ? (_languageService?["tg_proxy_enabled"] ?? "MTProto proxy enabled. Reconnecting…")
                : (_languageService?["tg_proxy_disabled"] ?? "MTProto proxy disabled. Reconnecting…");

            if (HasAccounts)
                await ReconnectForProxyAsync().ConfigureAwait(true);
            else
                NotifyChanged();
        }

        private async Task ReconnectForProxyAsync()
        {
            if (_telegramService == null)
                return;

            IsBusy = true;
            try
            {
                TelegramOperationResult result = await _telegramService.ReconnectAfterProxyChangeAsync();
                AuthState = result.AuthState;
                if (!result.Success && !string.IsNullOrEmpty(result.ErrorMessage))
                    StatusMessage = result.ErrorMessage;
                else if (result.Success)
                    StatusMessage = _store.MtProxyEnabled
                        ? (_languageService?["tg_proxy_connected"] ?? "Connected via MTProto proxy.")
                        : (_languageService?["tg_proxy_direct"] ?? "Connected without proxy.");

                if (result.Success)
                {
                    await RefreshChatsQuietAsync().ConfigureAwait(true);
                    if (IsChatOpen)
                        ReloadMessages();
                }
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        private async Task AddAccountAsync()
        {
            if (_telegramService == null)
                return;

            if (!HasApiCredentials)
            {
                IsApiSetupOpen = true;
                AuthState = TelegramAuthState.NeedApiCredentials;
                NotifyChanged();
                return;
            }

            IsAccountsMenuOpen = false;
            IsBusy = true;
            StatusMessage = string.Empty;
            _loginPhone = string.Empty;
            _loginCode = string.Empty;
            _loginPassword = string.Empty;
            ClearQrImage();
            try
            {
                TelegramOperationResult result = await _telegramService.StartAddAccountAsync();
                AuthState = result.AuthState;
                if (!result.Success && !string.IsNullOrEmpty(result.ErrorMessage))
                    StatusMessage = result.ErrorMessage;
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        private async Task StartQrLoginAsync()
        {
            if (_telegramService == null)
                return;

            if (!HasApiCredentials)
            {
                IsApiSetupOpen = true;
                AuthState = TelegramAuthState.NeedApiCredentials;
                NotifyChanged();
                return;
            }

            IsAccountsMenuOpen = false;
            IsBusy = true;
            StatusMessage = string.Empty;
            _loginPhone = string.Empty;
            _loginCode = string.Empty;
            _loginPassword = string.Empty;
            ClearQrImage();
            try
            {
                TelegramOperationResult result = await _telegramService.StartQrLoginAsync();
                AuthState = result.AuthState;
                ApplyCodeDeliveryHint(result);
                if (!result.Success && !string.IsNullOrEmpty(result.ErrorMessage))
                    StatusMessage = result.ErrorMessage;
                else
                    await RefreshQrImageAsync();
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        private async Task ContinueLoginAsync()
        {
            if (_telegramService == null)
                return;

            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                string phone = AuthState == TelegramAuthState.NeedPhone ? _loginPhone : null;
                string code = AuthState == TelegramAuthState.NeedCode ? _loginCode : null;
                string password = AuthState == TelegramAuthState.NeedPassword ? _loginPassword : null;
                TelegramOperationResult result = await _telegramService.ContinueLoginAsync(phone, code, password);
                AuthState = result.AuthState;
                ApplyCodeDeliveryHint(result);
                if (!result.Success)
                {
                    StatusMessage = result.ErrorMessage ?? "Login failed";
                    return;
                }

                if (result.AuthState == TelegramAuthState.Ready)
                {
                    _store = _telegramService.LoadStore();
                    await RefreshChatsQuietAsync();
                    _loginPhone = string.Empty;
                    _loginCode = string.Empty;
                    _loginPassword = string.Empty;
                    CodeDeliveryHint = string.Empty;
                }
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        private async Task ResendCodeAsync()
        {
            if (_telegramService == null)
                return;

            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                TelegramOperationResult result = await _telegramService.ResendVerificationCodeAsync();
                AuthState = result.AuthState;
                ApplyCodeDeliveryHint(result);
                if (!result.Success)
                    StatusMessage = result.ErrorMessage ?? "Resend failed";
                else
                    StatusMessage = _languageService?["tg_code_resent"] ?? "Requested another delivery method.";
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        private void ApplyCodeDeliveryHint(TelegramOperationResult result)
        {
            if (!string.IsNullOrWhiteSpace(result?.CodeDeliveryHint))
                CodeDeliveryHint = result.CodeDeliveryHint;
            else if (_telegramService != null && !string.IsNullOrWhiteSpace(_telegramService.LastCodeDeliveryHint))
                CodeDeliveryHint = _telegramService.LastCodeDeliveryHint;
        }

        private async Task CancelLoginAsync()
        {
            if (_telegramService == null)
                return;

            await _telegramService.CancelLoginAsync();
            AuthState = HasAccounts ? TelegramAuthState.Ready : TelegramAuthState.LoggedOut;
            StatusMessage = string.Empty;
            CodeDeliveryHint = string.Empty;
            ClearQrImage();
            NotifyChanged();
        }

        private void ClearQrImage()
        {
            _qrLoginImageDataUrl = string.Empty;
            _lastRenderedQrUrl = string.Empty;
        }

        private async Task RefreshQrImageAsync()
        {
            if (_telegramService == null || _qrService == null)
                return;

            string url = _telegramService.LastQrLoginUrl;
            if (string.IsNullOrEmpty(url) || string.Equals(url, _lastRenderedQrUrl, StringComparison.Ordinal))
                return;

            try
            {
                byte[] png = await _qrService.GenerateQrPngAsync(url, 512);
                if (png == null || png.Length == 0)
                    return;

                _lastRenderedQrUrl = url;
                _qrLoginImageDataUrl = "data:image/png;base64," + Convert.ToBase64String(png);
                NotifyChanged();
            }
            catch (Exception)
            {
            }
        }

    }
}
