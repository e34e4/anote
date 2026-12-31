// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace SilentNotes.Services
{
    /// <summary>
    /// No-op schedule used on platforms without WorkManager-style background jobs.
    /// Also holds shared interval normalization constants.
    /// </summary>
    public class TelegramBackgroundCheckSchedule : ITelegramBackgroundCheckSchedule
    {
        /// <summary>Default background check interval in minutes.</summary>
        public const int DefaultIntervalMinutes = 15;

        /// <summary>Minimum interval allowed by Android WorkManager for periodic jobs.</summary>
        public const int MinimumIntervalMinutes = 15;

        /// <summary>
        /// Normalizes a configured interval in minutes: values &lt;= 0 mean disabled (0),
        /// positive values below 15 are clamped to 15.
        /// </summary>
        public static int NormalizeIntervalMinutes(int minutes)
        {
            if (minutes <= 0)
                return 0;
            return minutes < MinimumIntervalMinutes ? MinimumIntervalMinutes : minutes;
        }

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
