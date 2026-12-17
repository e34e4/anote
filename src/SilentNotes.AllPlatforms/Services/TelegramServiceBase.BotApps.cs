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
        public async Task<TelegramOperationResult> ClickBotButtonAsync(
            string chatKey,
            TelegramBotButtonModel button,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (button == null)
                return TelegramOperationResult.Fail("Button is required.");
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                if (!string.IsNullOrEmpty(button.Url) || button.IsWebApp)
                    return await OpenBotAppUrlAsync(chatKey, button, runtime.AccountId, cancellationToken).ConfigureAwait(false);

                if (!string.IsNullOrEmpty(button.Data))
                {
                    InputPeer peer = ResolveInputPeer(runtime, chatKey);
                    byte[] data = Encoding.UTF8.GetBytes(button.Data);
                    Messages_BotCallbackAnswer answer = await runtime.Client.Messages_GetBotCallbackAnswer(
                        peer,
                        button.MessageId,
                        data).ConfigureAwait(false);

                    return new TelegramOperationResult
                    {
                        Success = true,
                        AuthState = runtime.AuthState,
                        Url = answer?.url,
                        ErrorMessage = answer?.message,
                    };
                }

                // Reply-keyboard style: send the button label as a normal message (commands start with /).
                return await SendTextMessageAsync(
                    chatKey,
                    button.Text ?? string.Empty,
                    runtime.AccountId,
                    format: TelegramTextFormat.None,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public Task<TelegramOperationResult> OpenBotAppUrlAsync(
            string chatKey,
            TelegramBotButtonModel button,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (button == null || string.IsNullOrWhiteSpace(button.Url))
                return Task.FromResult(TelegramOperationResult.Fail("Button URL is required."));

            TelegramAuthState state = GetAuthState(accountId);
            return Task.FromResult(new TelegramOperationResult
            {
                Success = true,
                AuthState = state,
                Url = button.Url,
            });
        }

        /// <summary>
        /// Theme JSON passed to Mini Apps so telegram-web-app.js can initialize.
        /// </summary>
        private const string BotWebAppThemeParamsJson =
            "{\"bg_color\":\"#1c1c1e\",\"secondary_bg_color\":\"#2c2c2e\",\"text_color\":\"#ffffff\","
            + "\"hint_color\":\"#8e8e93\",\"link_color\":\"#64b5ef\",\"button_color\":\"#2481cc\","
            + "\"button_text_color\":\"#ffffff\",\"header_bg_color\":\"#1c1c1e\",\"accent_text_color\":\"#64b5ef\","
            + "\"section_bg_color\":\"#1c1c1e\",\"section_header_text_color\":\"#8e8e93\","
            + "\"subtitle_text_color\":\"#8e8e93\",\"destructive_text_color\":\"#ff453a\"}";

        /// <summary>
        /// Hosts a Telegram Mini App in an in-app WebView (with JS bridge). Returns true when the
        /// platform presented the app itself; false means the caller may open <see cref="BotWebAppHostRequest.Url"/>
        /// in a fallback browser.
        /// </summary>
        protected virtual Task<bool> PresentBotWebAppAsync(
            BotWebAppHostRequest request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(false);
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> OpenBotMainAppAsync(
            string chatKey,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(chatKey))
                return TelegramOperationResult.Fail("Chat key is required.");
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                if (!runtime.PeerByChatKey.TryGetValue(chatKey, out IPeerInfo peerInfo) || peerInfo is not User user || !user.IsBot)
                    return TelegramOperationResult.Fail("Only bots can open a Mini App.", runtime.AuthState);

                InputPeer peer = user.ToInputPeer();
                var inputUser = new InputUser(user.id, user.access_hash);

                Users_UserFull full = await runtime.Client.Users_GetFullUser(inputUser).ConfigureAwait(false);
                BotMenuButton menu = full?.full_user?.bot_info?.menu_button as BotMenuButton;
                if (menu == null || string.IsNullOrWhiteSpace(menu.url))
                    return TelegramOperationResult.Fail("This bot has no Open app.", runtime.AuthState);

                var themeParams = new DataJSON { data = BotWebAppThemeParamsJson };
                WebViewResult webView = await runtime.Client.Messages_RequestWebView(
                    peer,
                    inputUser,
                    platform: "android",
                    url: menu.url,
                    theme_params: themeParams,
                    from_bot_menu: true,
                    silent: true).ConfigureAwait(false);

                if (webView is not WebViewResultUrl result || string.IsNullOrWhiteSpace(result.url))
                    return TelegramOperationResult.Fail("Bot app did not return a URL.", runtime.AuthState);

                string appLabel = string.IsNullOrWhiteSpace(menu.text) ? "Open" : menu.text;
                lock (runtime.Gate)
                {
                    TelegramChatModel chat = runtime.Chats.FirstOrDefault(c => string.Equals(c.Id, chatKey, StringComparison.Ordinal));
                    if (chat != null)
                    {
                        chat.HasBotApp = true;
                        chat.BotAppLabel = appLabel;
                    }
                }

                bool hasQueryId = result.flags.HasFlag(WebViewResultUrl.Flags.has_query_id);
                long queryId = result.query_id;
                Client client = runtime.Client;
                var hostRequest = new BotWebAppHostRequest
                {
                    Url = result.url,
                    Title = string.IsNullOrWhiteSpace(user.first_name) ? appLabel : user.first_name,
                    QueryId = queryId,
                    HasQueryId = hasQueryId,
                    ProlongAsync = async ct =>
                    {
                        if (!hasQueryId || client == null)
                            return;
                        await client.Messages_ProlongWebView(peer, inputUser, queryId, silent: true)
                            .ConfigureAwait(false);
                    },
                    SendWebAppDataAsync = async (buttonText, data, ct) =>
                    {
                        if (client == null)
                            return;
                        long randomId = BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0);
                        await client.Messages_SendWebViewData(
                            inputUser,
                            randomId,
                            buttonText ?? string.Empty,
                            data ?? string.Empty).ConfigureAwait(false);
                    },
                    InvokeCustomMethodAsync = async (method, paramsJson, ct) =>
                    {
                        if (client == null)
                            throw new InvalidOperationException("Account is not connected.");
                        DataJSON reply = await client.Bots_InvokeWebViewCustomMethod(
                            inputUser,
                            method ?? string.Empty,
                            new DataJSON { data = string.IsNullOrWhiteSpace(paramsJson) ? "{}" : paramsJson })
                            .ConfigureAwait(false);
                        return reply?.data ?? "{}";
                    },
                };

                if (await PresentBotWebAppAsync(hostRequest, cancellationToken).ConfigureAwait(false))
                {
                    return new TelegramOperationResult
                    {
                        Success = true,
                        AuthState = runtime.AuthState,
                    };
                }

                return new TelegramOperationResult
                {
                    Success = true,
                    AuthState = runtime.AuthState,
                    Url = result.url,
                };
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, GetAuthState(accountId));
            }
        }

    }
}
