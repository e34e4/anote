// Copyright © 2023 Martin Stoeckli.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.ViewModels;
using SilentNotes.Workers;

namespace SilentNotes.Views
{
    public partial class NoteRepositoryPage : PageBase
    {
	/// <summary>
	/// Reloads the booky tab after its bookmarks were merged with the shared Booky bookmarks file.
	/// </summary>
	private void OnBookyChanged()
	{
		_bookyViewModel?.Reload();
		RequestStateHasChanged();
	}

	/// <summary>
	/// Handles a calendar intent which was received from another application.
	/// </summary>
	private void OnCalendarIntent()
	{
		InvokeAsync(ConsumeCalendarIntent);
	}

	private async Task ConsumeCalendarIntent()
	{
		CalendarIntentRequest request = CalendarIntentRequest.Pending;
		if (request == null)
			return;

		CalendarIntentRequest.Pending = null;
		SetActiveTab(5);
		await _calendarViewModel.HandleIntentAsync(request);
		StateHasChanged();
	}

	/// <summary>
	/// Handles a clock intent which was received from the alarm which just fired.
	/// </summary>
	private void OnClockIntent()
	{
		InvokeAsync(ConsumeClockIntent);
	}

	private async Task ConsumeClockIntent()
	{
		ClockIntentRequest request = ClockIntentRequest.Pending;
		if (request == null)
			return;

		ClockIntentRequest.Pending = null;
		SetActiveTab(6);
		await _clockViewModel.HandleIntentAsync(request);
		StateHasChanged();
	}

	/// <summary>
	/// Reloads the sms tab after a message was received or sent by the system.
	/// </summary>
	private void OnSmsChanged()
	{
		_smsViewModel?.Reload();
		RequestStateHasChanged();
	}

	private void OnVoiceNoteChanged()
	{
		_voiceViewModel?.Refresh();
		if (ViewModel != null)
		{
			RepositoryStorageService.LoadRepositoryOrDefault(out NoteRepositoryModel repo);
			ViewModel.Model = repo;
		}
		RequestStateHasChanged();
	}

	/// <summary>
	/// Reloads the notes after another component added or changed notes.
	/// </summary>
	private void OnNotesChanged()
	{
		if (ViewModel != null)
		{
			RepositoryStorageService.LoadRepositoryOrDefault(out NoteRepositoryModel repo);
			ViewModel.Model = repo;
			// Model setter fills FilteredNotes without tag/search filters; re-apply so the
			// ordinary-note safety net can clear a stale widget-tag filter.
			_ = ViewModel.InitializeTagTree();
		}
		RequestStateHasChanged();
	}

	private void OnPhoneIntent()
	{
		InvokeAsync(() =>
		{
			PhoneIntentRequest request = PhoneIntentRequest.Pending;
			if (request == null)
				return;

			PhoneIntentRequest.Pending = null;
			SetActiveTab(11);
			_phoneViewModel?.HandleIntent(request);
			StateHasChanged();
		});
	}

	private void OnSmsIntent()
	{
		InvokeAsync(() =>
		{
			SmsIntentRequest request = SmsIntentRequest.Pending;
			if (request == null)
				return;

			SmsIntentRequest.Pending = null;
			SetActiveTab(7);
			_smsViewModel?.HandleIntent(request);
			StateHasChanged();
		});
	}

	private void OnTabIntent()
	{
		InvokeAsync(() =>
		{
			TabIntentRequest request = TabIntentRequest.Pending;
			if (request == null)
				return;

			TabIntentRequest.Pending = null;
			int targetTab = Math.Clamp(request.TabIndex, 0, MainViewTabCatalog.MaxTabIndex);
			SetActiveTab(targetTab);
			if (request.AutoStartQrScan && targetTab == 8 && _qrViewModel != null && _qrViewModel.IsScanSupported)
				_ = _qrViewModel.ScanAsync();
			StateHasChanged();
		});
	}

	private void OnMediaIntent()
	{
		InvokeAsync(() =>
		{
			MediaIntentRequest request = MediaIntentRequest.Pending;
			if (request == null)
				return;

			MediaIntentRequest.Pending = null;
			SetActiveTab(14);
			_playerViewModel?.HandleIntent(request);
			StateHasChanged();
		});
	}

	private void OnTelegramLinkIntent()
	{
		InvokeAsync(async () =>
		{
			TelegramLinkRequest request = TelegramLinkRequest.Pending;
			if (request == null)
				return;

			TelegramLinkRequest.Pending = null;
			SetActiveTab(17);
			await HandleTelegramLinkAsync(request.Link);
			StateHasChanged();
		});
	}

	private void OnScreenRecordIntent()
	{
		InvokeAsync(async () =>
		{
			ScreenRecordIntentRequest request = ScreenRecordIntentRequest.Pending;
			if (request == null)
				return;

			ScreenRecordIntentRequest.Pending = null;
			SetActiveTab(9);
			if (_recViewModel != null)
				await _recViewModel.StartScreenRecordingFromIntentAsync();
			StateHasChanged();
		});
	}

	private async Task HandleTelegramLinkAsync(string link)
	{
		if (_telegramViewModel == null || string.IsNullOrWhiteSpace(link))
			return;
		await _telegramViewModel.HandleTelegramLinkAsync(link);
	}

	private void OnDocumentIntent()
	{
		InvokeAsync(() =>
		{
			DocumentIntentRequest request = DocumentIntentRequest.Pending;
			if (request == null)
				return;

			DocumentIntentRequest.Pending = null;
			SetActiveTab(15);
			_readerViewModel?.HandleIntent(request);
			StateHasChanged();
		});
	}

	/// <inheritdoc/>
	protected override void OnAfterResume(bool newNoteShared, bool safesClosed)
	{
		base.OnAfterResume(newNoteShared, safesClosed);

		bool reload = newNoteShared || safesClosed;
		if (!reload)
		{
			// Also reload if repository has changed
			RepositoryStorageLoadResult loadResult = RepositoryStorageService.LoadRepositoryOrDefault(out NoteRepositoryModel newRepositoryModel);
			reload = !object.ReferenceEquals(ViewModel.Model, newRepositoryModel);
			if (!reload)
			{
				long oldFingerprint = ViewModel.Model.GetModificationFingerprint();
				long newFingerprint = newRepositoryModel.GetModificationFingerprint();
				reload = oldFingerprint != newFingerprint;
			}
		}

		// Prefer applying a pending search result over a reload wipe when returning from the
		// global search page.
		SearchIntentRequest pendingSearch = SearchIntentRequest.Pending;
		if (pendingSearch != null)
		{
			SearchIntentRequest.Pending = null;
			ApplySearchFilter(pendingSearch.TabIndex, pendingSearch.Filter);
			SetActiveTab(Math.Clamp(pendingSearch.TabIndex, 0, MainViewTabCatalog.MaxTabIndex));
			_passwordViewModel?.EnsureLoaded();
			_telegramViewModel?.SyncFromService();
			InvokeAsync(StateHasChanged);
			return;
		}

		// Prefer applying a pending tab intent over a reload wipe when returning from the
		// floating quick menu / external launcher / command palette.
		TabIntentRequest pendingTab = TabIntentRequest.Pending;
		if (pendingTab != null)
		{
			TabIntentRequest.Pending = null;
			int targetTab = Math.Clamp(pendingTab.TabIndex, 0, MainViewTabCatalog.MaxTabIndex);
			SetActiveTab(targetTab);
			if (pendingTab.AutoStartQrScan && targetTab == 8 && _qrViewModel != null && _qrViewModel.IsScanSupported)
				_ = _qrViewModel.ScanAsync();
			_passwordViewModel?.EnsureLoaded();
			_telegramViewModel?.SyncFromService();
			InvokeAsync(StateHasChanged);
			return;
		}

		if (reload)
		{
			// Avoid wiping an in-progress Telegram login when leaving/returning to the app.
			if (_telegramViewModel != null && _telegramViewModel.IsLoginFlow)
			{
				_telegramViewModel.SyncFromService();
				InvokeAsync(StateHasChanged);
			}
			else
			{
				Navigation.NavigateReload();
			}
		}
		else
		{
			// File-picker resume can recreate timing gaps; resync password list from the singleton vault.
			_passwordViewModel?.EnsureLoaded();
			_telegramViewModel?.SyncFromService();
			if (_activeTab == 16 || _activeTab == 17)
				InvokeAsync(StateHasChanged);
		}
	}

    }
}
