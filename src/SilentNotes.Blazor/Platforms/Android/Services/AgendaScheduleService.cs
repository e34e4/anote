// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using SilentNotes;
using SilentNotes.Services;

namespace SilentNotes.Platforms.Services
{
    /// <summary>Android alarms for the daily agenda notification and agenda automation checks.</summary>
    internal sealed class AndroidAgendaScheduleService : AgendaScheduleService
    {
        private readonly IAppContextService _appContext;

        public AndroidAgendaScheduleService(IAppContextService appContext)
        {
            _appContext = appContext;
            try
            {
                EnsureScheduled();
            }
            catch (System.Exception)
            {
            }
        }

        /// <inheritdoc/>
        public override bool IsSupported
        {
            get { return true; }
        }

        /// <inheritdoc/>
        public override void EnsureScheduled()
        {
            AgendaAlarmScheduler.Reschedule(_appContext?.Context);
        }

        /// <inheritdoc/>
        public override void Reschedule()
        {
            EnsureScheduled();
        }
    }
}
