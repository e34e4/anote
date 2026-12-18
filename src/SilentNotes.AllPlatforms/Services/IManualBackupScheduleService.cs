// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace SilentNotes.Services
{
    /// <summary>
    /// Starts the in-process backup check and, on Android, the background WorkManager job.
    /// </summary>
    public interface IManualBackupScheduleService
    {
        /// <summary>
        /// Starts periodic checks using the schedule currently stored in settings.
        /// An already registered background job is left in place.
        /// </summary>
        void EnsureScheduled();

        /// <summary>
        /// Restarts the schedule after the user changes the interval, retention or password.
        /// </summary>
        void Reschedule();
    }
}
