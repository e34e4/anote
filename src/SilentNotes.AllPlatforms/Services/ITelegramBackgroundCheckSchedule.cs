// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace SilentNotes.Services
{
    /// <summary>
    /// Schedules periodic background Telegram update checks on platforms that support it (Android WorkManager).
    /// </summary>
    public interface ITelegramBackgroundCheckSchedule
    {
        /// <summary>
        /// Registers the periodic background check if enabled, without resetting an already queued run.
        /// </summary>
        void EnsureScheduled();

        /// <summary>
        /// Cancels or updates the periodic background check after settings change.
        /// </summary>
        void Reschedule();
    }
}
