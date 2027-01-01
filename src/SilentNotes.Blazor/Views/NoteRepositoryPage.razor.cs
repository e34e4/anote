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
using Microsoft.JSInterop;
using MudBlazor;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.ViewModels;
using SilentNotes.Workers;

namespace SilentNotes.Views
{
    public partial class NoteRepositoryPage : PageBase
    {
	///////////////////////////////////////////////////////////////////////////////////////////////
	private MudInput<string> _filterInput;
	private bool _isOverflowMenuOpen;
	private NotesTab _notesTab;
	private MudIconButton _tagsButton;
	private MudBaseButton _syncButton;
	private BringNoteIntoViewMessage _pendingScrollIntoView;
	private MudTreeItemWrapper _tagsRootNode;
	/// <summary>Remembers the active tab across page reloads (e.g. after closing the image/video viewer).</summary>
	private static int _persistedActiveTab = 0;
	private int _activeTab = _persistedActiveTab;
	private List<int> _mainTabDisplayOrder = SettingsModel.GetDefaultMainTabOrder();
	private NoteRepositoryModel _noteRepositoryModel;
	private ClipboardViewModel _clipboardViewModel;
	private BookyViewModel _bookyViewModel;
	private ContactsViewModel _contactsViewModel;
	private RssViewModel _rssViewModel;
	private CalculatorViewModel _calculatorViewModel;
	private CalendarViewModel _calendarViewModel;
	private bool _dateToolsOpen;
	private ClockViewModel _clockViewModel;
	private SmsViewModel _smsViewModel;
	private QrViewModel _qrViewModel;
	private RecViewModel _recViewModel;
	private FileViewModel _fileViewModel;
	private PhoneViewModel _phoneViewModel;
	private CameraViewModel _cameraViewModel;
	private MailViewModel _mailViewModel;
	private PlayerViewModel _playerViewModel;
	private ReaderViewModel _readerViewModel;
	private PasswordViewModel _passwordViewModel;
	private TelegramViewModel _telegramViewModel;
	private AbroViewModel _abroViewModel;
	private VoiceViewModel _voiceViewModel;

	/// <summary>
	/// Initializes a new instance of the <see cref="NoteRepositoryPage"/> class.
	/// </summary>
	protected override async Task OnInitializedAsync()
	{
		BackRoute = null; // Close the application when navigating back
		RepositoryStorageLoadResult loadResult = RepositoryStorageService.LoadRepositoryOrDefault(out NoteRepositoryModel noteRepositoryModel);
		_noteRepositoryModel = noteRepositoryModel;

		ViewModel = new NoteRepositoryViewModel(
			noteRepositoryModel,
			LanguageService,
			Navigation,
			FeedbackService,
			ThemeService,
			SettingsService,
			EnvironmentService,
			FolderPickerService,
			FilePickerService,
			SynchronizationService,
			CryptoRandomSource,
			RepositoryStorageService,
			SafeKeyService,
			MessengerService
		);
		await ViewModel.InitializeTagTree();
		_tagsRootNode = new MudTreeItemWrapper(ViewModel.TagsRootNode, null);
		ReloadMainTabDisplayOrder();

		SettingsModel settings = SettingsService.LoadSettingsOrDefault();
		if (settings.IsMainTabHidden(_activeTab))
			_activeTab = 0;

		// Reschedule alarms on startup only when the Clock tab is visible.
		if (!settings.IsMainTabHidden(6))
		{
			EnsureTabViewModel(6);
			_ = _clockViewModel.RescheduleAsync();
		}

		// When the app was started by a calendar intent, the calendar tab is opened and shows it.
		CalendarIntentRequest pendingCalendarIntent = CalendarIntentRequest.Pending;
		if (pendingCalendarIntent != null)
		{
			CalendarIntentRequest.Pending = null;
			SetActiveTab(5);
			_calendarViewModel.QueueIntent(pendingCalendarIntent);
		}

		// When the app was started because an alarm is ringing, the clock tab is opened.
		ClockIntentRequest pendingClockIntent = ClockIntentRequest.Pending;
		if (pendingClockIntent != null)
		{
			ClockIntentRequest.Pending = null;
			SetActiveTab(6);
			_clockViewModel.QueueIntent(pendingClockIntent);
		}

		// When the app was started by a dial/tel intent or incoming call, the phone tab is opened.
		PhoneIntentRequest pendingPhoneIntent = PhoneIntentRequest.Pending;
		if (pendingPhoneIntent != null)
		{
			PhoneIntentRequest.Pending = null;
			SetActiveTab(11);
			_phoneViewModel.HandleIntent(pendingPhoneIntent);
		}

		// When the app was started by an sms/smsto intent or a contact SMS action, open the SMS tab.
		SmsIntentRequest pendingSmsIntent = SmsIntentRequest.Pending;
		if (pendingSmsIntent != null)
		{
			SmsIntentRequest.Pending = null;
			SetActiveTab(7);
			_smsViewModel.HandleIntent(pendingSmsIntent);
		}

		// When a tab was selected from the floating button menu or command palette, activate it.
		TabIntentRequest pendingTabIntent = TabIntentRequest.Pending;
		if (pendingTabIntent != null)
		{
			TabIntentRequest.Pending = null;
			int targetTab = Math.Clamp(pendingTabIntent.TabIndex, 0, MainViewTabCatalog.MaxTabIndex);
			SetActiveTab(targetTab);
			if (pendingTabIntent.AutoStartQrScan && targetTab == 8 && _qrViewModel != null && _qrViewModel.IsScanSupported)
				_ = _qrViewModel.ScanAsync();
		}

		// When the app was started by a media VIEW/SEND intent, open the Player tab.
		MediaIntentRequest pendingMediaIntent = MediaIntentRequest.Pending;
		if (pendingMediaIntent != null)
		{
			MediaIntentRequest.Pending = null;
			SetActiveTab(14);
			_playerViewModel.HandleIntent(pendingMediaIntent);
		}

		// When the app was started by a document VIEW/SEND intent, open the Reader tab.
		DocumentIntentRequest pendingDocumentIntent = DocumentIntentRequest.Pending;
		if (pendingDocumentIntent != null)
		{
			DocumentIntentRequest.Pending = null;
			SetActiveTab(15);
			_readerViewModel.HandleIntent(pendingDocumentIntent);
		}

		// When the app was started by a Telegram deep link (t.me / tg://), open the TG tab.
		TelegramLinkRequest pendingTelegramLink = TelegramLinkRequest.Pending;
		if (pendingTelegramLink != null)
		{
			TelegramLinkRequest.Pending = null;
			SetActiveTab(17);
			_ = HandleTelegramLinkAsync(pendingTelegramLink.Link);
		}

		ScreenRecordIntentRequest pendingScreenRecord = ScreenRecordIntentRequest.Pending;
		if (pendingScreenRecord != null)
		{
			ScreenRecordIntentRequest.Pending = null;
			SetActiveTab(9);
			_ = _recViewModel.StartScreenRecordingFromIntentAsync();
		}

		// A global search result wants to show the matching tab with a filter applied.
		SearchIntentRequest pendingSearch = SearchIntentRequest.Pending;
		if (pendingSearch != null)
		{
			SearchIntentRequest.Pending = null;
			int targetTab = Math.Clamp(pendingSearch.TabIndex, 0, MainViewTabCatalog.MaxTabIndex);
			SetActiveTab(targetTab);
			ApplySearchFilter(targetTab, pendingSearch.Filter);
		}

		// Ensure the initially active tab has its ViewModel initialized before first render.
		EnsureTabViewModel(_activeTab);

		MessengerService.Register<BringNoteIntoViewMessage>(
			this, (recipient, message) => _pendingScrollIntoView = message);
		MessengerService.Register<SynchronizationIsRunningChangedMessage>(
			this, (recipient, message) => RequestStateHasChanged());
		MessengerService.Register<BookyChangedMessage>(
			this, (recipient, message) => OnBookyChanged());
		MessengerService.Register<CalendarIntentMessage>(
			this, (recipient, message) => OnCalendarIntent());
		MessengerService.Register<ClockIntentMessage>(
			this, (recipient, message) => OnClockIntent());
		MessengerService.Register<SmsChangedMessage>(
			this, (recipient, message) => OnSmsChanged());
		MessengerService.Register<PhoneIntentMessage>(
			this, (recipient, message) => OnPhoneIntent());
		MessengerService.Register<SmsIntentMessage>(
			this, (recipient, message) => OnSmsIntent());
		MessengerService.Register<TabIntentMessage>(
			this, (recipient, message) => OnTabIntent());
		MessengerService.Register<MediaIntentMessage>(
			this, (recipient, message) => OnMediaIntent());
		MessengerService.Register<DocumentIntentMessage>(
			this, (recipient, message) => OnDocumentIntent());
		MessengerService.Register<TelegramLinkMessage>(
			this, (recipient, message) => OnTelegramLinkIntent());
		MessengerService.Register<ScreenRecordIntentMessage>(
			this, (recipient, message) => OnScreenRecordIntent());
		MessengerService.Register<VoiceNoteChangedMessage>(
			this, (recipient, message) => OnVoiceNoteChanged());
		MessengerService.Register<NotesChangedMessage>(
			this, (recipient, message) => OnNotesChanged());

		if (loadResult == RepositoryStorageLoadResult.InvalidRepository)
			throw new Exception("Invalid repository");
	}

	/// <inheritdoc/>
	protected override void OnParametersSet()
	{
		ReloadMainTabDisplayOrder();
		if (!string.IsNullOrEmpty(BringToViewNoteId))
		{
			_pendingScrollIntoView = new BringNoteIntoViewMessage(Guid.Parse(BringToViewNoteId), false);
		}
	}

	/// <inheritdoc/>
	protected override async Task OnAfterRenderAsync(bool firstRender)
	{
		if (firstRender)
		{
			await KeyboardShortcuts.InitializeAsync(JSRuntime);
			KeyboardShortcuts
				.SetCloseMenuShortcut(new SnKeyboardShortcut(SnKey.Escape), OnCloseMenuOrDialog)
				.AddShortcut(new SnKeyboardShortcut("t", true), async () => { if (_tagsButton != null) await SnKeyboardShortcuts.SimulateClickAsync(_tagsButton); })
				.AddShortcut(new SnKeyboardShortcut("s", true), async () => await SnKeyboardShortcuts.SimulateClickAsync(_syncButton))
				.AddShortcut(new SnKeyboardShortcut("k", true), () => Navigation.NavigateTo(RouteNames.GlobalSearch))
				.AddShortcut(new SnKeyboardShortcut("n", true), () => ViewModel.NewNoteCommand.Execute(null))
				.AddShortcut(new SnKeyboardShortcut("l", true), () => ViewModel.NewChecklistCommand.Execute(null))
				.AddShortcut(new SnKeyboardShortcut("r", true), () => Navigation.NavigateTo(RouteNames.RecycleBin))
				.AddShortcut(new SnKeyboardShortcut("i", true), () => Navigation.NavigateTo(RouteNames.Info))
				.AddShortcut(new SnKeyboardShortcut(SnKey.Home, true), async () => { if (_activeTab == 0) await ScrollManager.ScrollToTopAsync("#content", ScrollBehavior.Auto); })
				.AddShortcut(new SnKeyboardShortcut(SnKey.End, true), async () => { if (_activeTab == 0) await ScrollManager.ScrollToBottomAsync("#content", ScrollBehavior.Auto); });
		}

		if (_pendingScrollIntoView != null)
		{
			await BringNoteIntoView(_pendingScrollIntoView);
			_pendingScrollIntoView = null;
		}
	}

	/// <inheritdoc/>
	protected override void OnStoringUnsavedData(StoreUnsavedDataMessage message)
	{
		base.OnStoringUnsavedData(message);
		ViewModel?.OnStoringUnsavedData();
	}

	/// <inheritdoc/>
	protected override void OnClosingPage()
	{
		base.OnClosingPage();
		MessengerService.Unregister<SynchronizationIsRunningChangedMessage>(this);
		MessengerService.Unregister<BringNoteIntoViewMessage>(this);
		MessengerService.Unregister<BookyChangedMessage>(this);
		MessengerService.Unregister<CalendarIntentMessage>(this);
		MessengerService.Unregister<ClockIntentMessage>(this);
		MessengerService.Unregister<SmsChangedMessage>(this);
		MessengerService.Unregister<PhoneIntentMessage>(this);
		MessengerService.Unregister<SmsIntentMessage>(this);
		MessengerService.Unregister<TabIntentMessage>(this);
		MessengerService.Unregister<MediaIntentMessage>(this);
		MessengerService.Unregister<DocumentIntentMessage>(this);
		MessengerService.Unregister<TelegramLinkMessage>(this);
		MessengerService.Unregister<ScreenRecordIntentMessage>(this);
		MessengerService.Unregister<VoiceNoteChangedMessage>(this);
		MessengerService.Unregister<NotesChangedMessage>(this);
	}


	private async Task ToggleVaultBiometricAsync()
	{
		if (_passwordViewModel == null)
			return;
		await _passwordViewModel.ToggleVaultBiometricAsync();
		StateHasChanged();
	}

	private async Task ImportPasswordsAsync()
	{
		if (_passwordViewModel == null)
			return;
		if (_passwordViewModel.ImportCommand is IAsyncRelayCommand asyncCommand)
			await asyncCommand.ExecuteAsync(null);
		else
			_passwordViewModel.ImportCommand.Execute(null);
		_passwordViewModel.EnsureLoaded();
		StateHasChanged();
	}

	private async Task ExportPasswordsJsonAsync()
	{
		if (_passwordViewModel == null)
			return;
		await _passwordViewModel.ExportBitwardenJsonAsync();
		StateHasChanged();
	}

	private async Task ExportPasswordsEncryptedAsync()
	{
		if (_passwordViewModel == null)
			return;
		await _passwordViewModel.ExportEncryptedVaultAsync();
		StateHasChanged();
	}

	private async Task OpenAiHistoryAsync()
	{
		_isOverflowMenuOpen = false;
		if (!AiChatLauncher.IsSupported)
		{
			FeedbackService.ShowToast(LanguageService["ask_ai_unavailable"]);
			return;
		}

		await AiChatLauncher.OpenConversationHistoryAsync();
	}

	private async Task HandleScrollJumpBackAsync()
	{
		if (_activeTab == 10 && _fileViewModel != null && _fileViewModel.CanNavigateUp)
		{
			if (_fileViewModel.NavigateUpCommand is IAsyncRelayCommand asyncCommand)
				await asyncCommand.ExecuteAsync(null);
			else
				_fileViewModel.NavigateUpCommand.Execute(null);
			StateHasChanged();
			return;
		}

		if (_activeTab == 14 && _playerViewModel != null && _playerViewModel.CanNavigateUp)
		{
			_playerViewModel.NavigateUpCommand.Execute(null);
			StateHasChanged();
			return;
		}

		if (_activeTab == 15 && _readerViewModel != null && _readerViewModel.CanNavigateUp && !_readerViewModel.HasOpenDocument)
		{
			_readerViewModel.NavigateUpCommand.Execute(null);
			StateHasChanged();
			return;
		}

		try
		{
			await JSRuntime.InvokeVoidAsync("anoteScrollJump.goBack");
		}
		catch
		{
		}
	}

	private async Task RefreshRssAsync()
	{
		if (_rssViewModel == null)
			return;
		await _rssViewModel.RefreshAsync();
		StateHasChanged();
	}

	/// <summary>
	/// Gets or sets the datacontext of this view.
	/// </summary>
	private NoteRepositoryViewModel ViewModel { get; set; }

	/// <summary>
	/// Gets or sets the note id which was passed in the routing.
	/// </summary>
	[Parameter]
	public string BringToViewNoteId { get; set; } = default!;

	/// <inheritdoc/>
	protected override bool OnCloseMenuOrDialog()
	{
		base.OnCloseMenuOrDialog();
		bool result = false;
		bool refreshNeeded = false;

		if (_isOverflowMenuOpen)
		{
			_isOverflowMenuOpen = false;
			result = true;
			refreshNeeded = true;
		}
		if (ViewModel.OrderToolbarVisible)
		{
			ViewModel.SelectOrderNote(null);
			result = true;
			refreshNeeded = true;
		}
		if (_notesTab != null && _notesTab.CloseFabMenuIfOpen())
		{
			result = true;
		}
		if (!result && (_activeTab == RssViewModel.TabIndex) && (_rssViewModel != null) && _rssViewModel.IsAnyOverlayOpen)
		{
			_rssViewModel.CloseOverlay();
			result = true;
			refreshNeeded = true;
		}
		if (!result && (_activeTab == 7) && (_smsViewModel != null) && _smsViewModel.IsConversationOpen)
		{
			// When a conversation is open in the sms tab, the back key closes it first.
			_smsViewModel.CloseConversation();
			result = true;
			refreshNeeded = true;
		}
		if (!result && (_activeTab == 8) && (_qrViewModel != null) && _qrViewModel.IsAnyOverlayOpen)
		{
			// When an overlay is open in the qr tab, the back key closes it first.
			_qrViewModel.CloseOverlay();
			result = true;
			refreshNeeded = true;
		}
		if (!result && (_activeTab == 10) && (_fileViewModel != null) && _fileViewModel.IsAnyOverlayOpen)
		{
			// When an overlay is open in the file tab, the back key closes it first.
			_fileViewModel.CloseOverlay();
			result = true;
			refreshNeeded = true;
		}
		if (!result && (_activeTab == 13) && (_mailViewModel != null) && _mailViewModel.IsAnyOverlayOpen)
		{
			// When a message, composer, or account overlay is open in the mail tab, close it first.
			_mailViewModel.CloseOverlay();
			result = true;
			refreshNeeded = true;
		}
		if (!result && (_activeTab == 14) && (_playerViewModel != null) && _playerViewModel.HasActiveMedia)
		{
			// Close the in-tab audio player first; stay on the Player tab.
			_playerViewModel.StopCommand.Execute(null);
			result = true;
			refreshNeeded = true;
		}
		if (!result && (_activeTab == 15) && (_readerViewModel != null) && _readerViewModel.HasOpenDocument)
		{
			// Close the open document first; stay on the Reader tab.
			_readerViewModel.CloseDocument();
			result = true;
			refreshNeeded = true;
		}
		if (!result && (_activeTab == 17) && (_telegramViewModel != null) && _telegramViewModel.IsAnyOverlayOpen)
		{
			// Close TG overlays / open chat first; stay on the TG tab.
			_telegramViewModel.CloseOverlay();
			result = true;
			refreshNeeded = true;
		}
		if (!result && (_activeTab == 17) && (_telegramViewModel != null) && _telegramViewModel.IsChatOpen)
		{
			_telegramViewModel.CloseChat();
			result = true;
			refreshNeeded = true;
		}
		if (!result && (_activeTab != 0))
		{
			// When a non-notes tab is open, the back key returns to the notes tab first.
			SetActiveTab(0);
			result = true;
			refreshNeeded = true;
		}

		if (refreshNeeded)
			StateHasChanged();
		return result;
	}

	/// <summary>
	/// Focus filter control for direct typing on Windows.
	/// On Android the focus will bring up the keyboard, which we want to avoid.
	/// </summary>
	private bool ShouldAutofocusToFilter
	{
		get { return EnvironmentService.Os == Services.OperatingSystem.Windows; }
	}


	private async Task BringNoteIntoView(BringNoteIntoViewMessage message)
	{
		string selector = string.Format("[data-note='{0}']", _pendingScrollIntoView.NoteId);
		var scrollBehavior = _pendingScrollIntoView.Smooth ? ScrollBehavior.Smooth : ScrollBehavior.Auto;
		await ScrollManager.ScrollIntoViewAsync(selector, scrollBehavior);
	}


	private string GetTagsTooltip()
	{
		return string.Join(", ", ViewModel.GetFilterTags());
	}


	private int HeaderPaddingTopPx
	{
		get
		{
			int visibleRows = Math.Max(1, (int)Math.Ceiling(_mainTabDisplayOrder.Count / 5.0));
			return 48 + (visibleRows * 40);
		}
	}

	private void ReloadMainTabDisplayOrder()
	{
		_mainTabDisplayOrder = SettingsService.LoadSettingsOrDefault().GetVisibleMainTabOrder();
	}

	/// <summary>
	/// Lazily initializes the ViewModel for <paramref name="tabIndex"/> so hidden or unvisited
	/// tabs do not pay startup initialization costs.
	/// </summary>
	private void EnsureTabViewModel(int tabIndex)
	{
		switch (tabIndex)
		{
			case 1:
				_clipboardViewModel ??= new ClipboardViewModel(
					ClipboardHistoryService,
					ClipboardService,
					SettingsService,
					ImageFileService,
					FeedbackService,
					LanguageService,
					ClipboardWebdavSyncService);
				break;
			case 2:
				_bookyViewModel ??= new BookyViewModel(
					_noteRepositoryModel,
					LanguageService,
					RepositoryStorageService,
					NativeBrowserService,
					EnvironmentService,
					BookySyncService,
					FeedbackService,
					AbroBrowserService,
					RssArticleCacheService,
					BookmarkLinkCheckService);
				break;
			case 3:
				_contactsViewModel ??= new ContactsViewModel(
					_noteRepositoryModel,
					LanguageService,
					RepositoryStorageService,
					ClipboardService,
					NativeBrowserService,
					FilePickerService,
					FeedbackService,
					MessengerService,
					DevicePhoneService);
				break;
			case 4:
				_calculatorViewModel ??= new CalculatorViewModel(LanguageService, SettingsService);
				break;
			case 5:
				_calendarViewModel ??= new CalendarViewModel(DeviceCalendarService, LanguageService, FeedbackService, RepositoryStorageService);
				break;
			case 6:
				_clockViewModel ??= new ClockViewModel(ClockService, LanguageService, FeedbackService, _noteRepositoryModel, RepositoryStorageService, CompassService, AbroBrowserService);
				break;
			case 7:
				_smsViewModel ??= new SmsViewModel(SmsService, LanguageService, FeedbackService, _noteRepositoryModel, DevicePhoneService);
				break;
			case 8:
				_qrViewModel ??= new QrViewModel(
					QrService,
					QrHistoryService,
					SettingsService,
					ClipboardService,
					NativeBrowserService,
					SharingService,
					FilePickerService,
					ImageFileService,
					LanguageService,
					FeedbackService);
				break;
			case 9:
				_recViewModel ??= new RecViewModel(
					AudioRecorderService,
					LanguageService,
					FeedbackService,
					ScreenRecorderService,
					ScreenshotGalleryService,
					RecVoiceMemoLauncher);
				break;
			case 10:
				_fileViewModel ??= new FileViewModel(
					WebdavFileService,
					SettingsService,
					FilePickerService,
					LanguageService,
					FeedbackService,
					ImageEditorService,
					CloudStorageClientFactory,
					NativeBrowserService,
					MessengerService,
					CryptoRandomSource,
					DataProtectionService);
				break;
			case 11:
				_phoneViewModel ??= new PhoneViewModel(
					DevicePhoneService,
					PhoneSpamService,
					FilePickerService,
					NativeBrowserService,
					_noteRepositoryModel,
					ClipboardService,
					LanguageService,
					FeedbackService);
				break;
			case 12:
				_cameraViewModel ??= new CameraViewModel(
					CameraService,
					SettingsService,
					FilePickerService,
					LanguageService,
					FeedbackService,
					ImageEditorService,
					DocumentCropService,
					OcrService,
					ClipboardService,
					RepositoryStorageService,
					MessengerService);
				break;
			case 13:
				_mailViewModel ??= new MailViewModel(
					MailService,
					FilePickerService,
					LanguageService,
					FeedbackService,
					NativeBrowserService,
					MessengerService,
					CryptoRandomSource,
					FolderPickerService);
				break;
			case 14:
				_playerViewModel ??= new PlayerViewModel(
					MediaPlayerService,
					LanguageService,
					FeedbackService,
					SettingsService,
					YtDlpDownloadPromptService);
				break;
			case 15:
				_readerViewModel ??= new ReaderViewModel(
					DocumentReaderService,
					LanguageService,
					FeedbackService,
					SettingsService);
				break;
			case 16:
				_passwordViewModel ??= new PasswordViewModel(
					PasswordVaultService,
					LanguageService,
					ClipboardService,
					FilePickerService,
					FeedbackService,
					NativeBrowserService,
					PasswordVaultSyncService,
					BiometricUnlockService,
					QrService,
					FolderPickerService);
				break;
			case 17:
				_telegramViewModel ??= new TelegramViewModel(
					TelegramService,
					FilePickerService,
					LanguageService,
					FeedbackService,
					NativeBrowserService,
					QrService,
					ClipboardService,
					WebdavQuickSaveService,
					MediaPlayerService);
				break;
			case RssViewModel.TabIndex:
				_rssViewModel ??= new RssViewModel(
					_noteRepositoryModel,
					LanguageService,
					RepositoryStorageService,
					RssArticleCacheService,
					FilePickerService,
					FeedbackService,
					WebdavQuickSaveService,
					WebdavFileService,
					NativeBrowserService);
				break;
			case AbroViewModel.TabIndex:
				_abroViewModel ??= new AbroViewModel(AbroBrowserService);
				break;
			case VoiceViewModel.TabIndex:
				_voiceViewModel ??= new VoiceViewModel(
					_noteRepositoryModel,
					LanguageService,
					RepositoryStorageService,
					Navigation,
					AssistantService,
					FeedbackService);
				break;
		}
	}

	/// <inheritdoc/>
	protected override void OnRedrawCurrentPage()
	{
		ReloadMainTabDisplayOrder();
	}

	/// <summary>
	/// Applies the filter text of a global search result to the matching tab view model.
	/// </summary>
	private void ApplySearchFilter(int tabIndex, string filter)
	{
		EnsureTabViewModel(tabIndex);
		filter ??= string.Empty;
		switch (tabIndex)
		{
			case 0:
				ViewModel.Filter = filter;
				break;
			case 1:
				_clipboardViewModel.Filter = filter;
				break;
			case 2:
				_bookyViewModel.Filter = filter;
				break;
			case 3:
				_contactsViewModel.Filter = filter;
				break;
			case 7:
				_smsViewModel.Filter = filter;
				break;
			case 11:
				_phoneViewModel.Filter = filter;
				break;
			case 13:
				_mailViewModel.Filter = filter;
				break;
			case 16:
				_passwordViewModel?.EnsureLoaded();
				if (_passwordViewModel != null)
					_passwordViewModel.Filter = filter;
				break;
			case 17:
				_telegramViewModel.Filter = filter;
				break;
			case 18:
				_rssViewModel.Filter = filter;
				break;
		}
	}

	/// <summary>
	/// Switches the visible tab of the note repository page.
	/// </summary>
	private void SetActiveTab(int index)
	{
		EnsureTabViewModel(index);
		_activeTab = index;
		_persistedActiveTab = index;
		if (index == 16)
			_passwordViewModel?.EnsureLoaded();
		if (index == RssViewModel.TabIndex && _rssViewModel != null && _rssViewModel.HasFeeds)
		{
			// Show cached articles immediately; remote fetch is manual via Refresh.
			_rssViewModel.LoadFromCache();
		}
	}

	/// <summary>
	/// Builds the css class of a tab button, highlighting the active tab.
	/// </summary>
	private string GetTabButtonClass(int index)
	{
		return (index == _activeTab) ? "tab-active" : null;
	}
    }
}
