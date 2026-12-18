// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Threading;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <summary>
    /// While the process is alive, checks every few minutes whether a scheduled backup is due.
    /// The due decision itself lives in <see cref="IManualBackupService.RunScheduledBackupIfDueAsync"/>.
    /// </summary>
    public class ManualBackupScheduleService : IManualBackupScheduleService
    {
        private readonly ISettingsService _settingsService;
        private readonly IManualBackupService _backupService;
        private readonly object _timerGate = new object();
        private Timer _timer;

        /// <summary>
        /// Initializes a new instance of the <see cref="ManualBackupScheduleService"/> class.
        /// </summary>
        public ManualBackupScheduleService(ISettingsService settingsService, IManualBackupService backupService)
        {
            _settingsService = settingsService;
            _backupService = backupService;
        }

        /// <inheritdoc/>
        public void EnsureScheduled()
        {
            Apply(resetBackgroundWork: false);
        }

        /// <inheritdoc/>
        public void Reschedule()
        {
            Apply(resetBackgroundWork: true);
        }

        /// <summary>
        /// Starts or stops the in-process timer. Platforms that can run while the app is closed
        /// override this and also register a background job.
        /// </summary>
        /// <param name="resetBackgroundWork">True when the background registration should be replaced.</param>
        protected virtual void Apply(bool resetBackgroundWork)
        {
            SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
            bool enabled = settings != null && settings.ManualBackupScheduleEnabled;
            lock (_timerGate)
            {
                _timer?.Dispose();
                _timer = null;
                if (!enabled || _backupService == null)
                    return;
                _timer = new Timer(OnTick, null, TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(15));
            }
        }

        private void OnTick(object state)
        {
            try
            {
                _backupService.RunScheduledBackupIfDueAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Backup", "Scheduled backup failed", ex);
            }
        }
    }
}
