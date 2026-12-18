// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace SilentNotes.Services
{
    /// <summary>
    /// Schedules the daily agenda notification and the background check that fires
    /// calendar-start and follow-up automation rules. Android implements this with AlarmManager.
    /// </summary>
    public interface IAgendaScheduleService
    {
        /// <summary>Gets a value indicating whether this platform can post the daily notification and run the background check.</summary>
        bool IsSupported { get; }

        /// <summary>Applies the schedule currently stored in settings without resetting a countdown that is already running.</summary>
        void EnsureScheduled();

        /// <summary>Rebuilds the schedule after the user changes the hour, the toggle, or the rules.</summary>
        void Reschedule();
    }
}
