// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System.Collections.Generic;
using System.Threading.Tasks;
using SilentNotes.Models;

namespace SilentNotes.Services
{
    /// <summary>Loads today's calendar events, due notes, and contact follow-ups.</summary>
    public interface IAgendaService
    {
        /// <summary>
        /// Gets the agenda for the local day.
        /// Notes inside a safe are included only when <paramref name="includeOpenSafeNotes"/> is true
        /// and that safe is unlocked. The home screen and notifications pass false so locked titles stay off the lock screen.
        /// </summary>
        Task<IReadOnlyList<AgendaItem>> GetTodayAsync(bool includeOpenSafeNotes);
    }
}
