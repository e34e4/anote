// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace SilentNotes.Services
{
    /// <summary>
    /// Registers the platform job that keeps Booky, the password vault, Abro tabs, and RSS
    /// fresh while aNote is not open. Platforms without a background scheduler no-op.
    /// </summary>
    public interface ISecondaryBackgroundSyncSchedule
    {
        /// <summary>
        /// Ensures the background job matches the current settings.
        /// An existing countdown is left in place.
        /// </summary>
        void EnsureScheduled();

        /// <summary>
        /// Replaces the background job after the user changes the setting.
        /// </summary>
        void Reschedule();
    }
}
