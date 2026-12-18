// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace SilentNotes.Services
{
    /// <summary>
    /// No-op schedule used where the platform has no WorkManager-style background job.
    /// Startup and shutdown sync still refresh the secondary stores when Wi-Fi is available.
    /// </summary>
    public class SecondaryBackgroundSyncSchedule : ISecondaryBackgroundSyncSchedule
    {
        /// <inheritdoc/>
        public virtual void EnsureScheduled()
        {
        }

        /// <inheritdoc/>
        public virtual void Reschedule()
        {
        }
    }
}
