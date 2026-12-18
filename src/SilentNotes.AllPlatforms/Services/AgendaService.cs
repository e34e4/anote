// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <inheritdoc/>
    public class AgendaService : IAgendaService
    {
        private readonly IRepositoryStorageService _repositoryService;
        private readonly IDeviceCalendarService _calendarService;
        private readonly ISafeKeyService _safeKeyService;

        /// <summary>
        /// Initializes a new instance of the <see cref="AgendaService"/> class.
        /// </summary>
        public AgendaService(
            IRepositoryStorageService repositoryService,
            IDeviceCalendarService calendarService = null,
            ISafeKeyService safeKeyService = null)
        {
            _repositoryService = repositoryService;
            _calendarService = calendarService;
            _safeKeyService = safeKeyService;
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<AgendaItem>> GetTodayAsync(bool includeOpenSafeNotes)
        {
            DateTime today = DateTime.Now;
            NoteRepositoryModel repository = LoadRepository();
            IReadOnlyList<DeviceEventModel> events = await LoadEventsAsync(today).ConfigureAwait(false);
            return AgendaComposer.Compose(
                today,
                events,
                repository,
                includeOpenSafeNotes,
                id => _safeKeyService != null && _safeKeyService.IsSafeOpen(id));
        }

        private NoteRepositoryModel LoadRepository()
        {
            try
            {
                if (_repositoryService == null)
                    return null;
                RepositoryStorageLoadResult result = _repositoryService.LoadRepositoryOrDefault(out NoteRepositoryModel repository);
                if (result == RepositoryStorageLoadResult.InvalidRepository
                    || repository == null
                    || object.ReferenceEquals(repository, NoteRepositoryModel.InvalidRepository))
                    return null;
                return repository;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private async Task<IReadOnlyList<DeviceEventModel>> LoadEventsAsync(DateTime today)
        {
            try
            {
                if (_calendarService == null || !_calendarService.IsSupported || !_calendarService.HasPermission)
                    return Array.Empty<DeviceEventModel>();
                IReadOnlyList<DeviceEventModel> events = await _calendarService
                    .GetEventsAsync(today.Date, today.Date.AddDays(1))
                    .ConfigureAwait(false);
                return events ?? Array.Empty<DeviceEventModel>();
            }
            catch (Exception)
            {
                return Array.Empty<DeviceEventModel>();
            }
        }
    }
}
