// Copyright © 2025 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace SilentNotes.Models
{
    /// <summary>
    /// Holds a pending dial/phone intent request when aNote is opened via a tel: link, dial intent,
    /// or missed-call / call-log notification.
    /// </summary>
    public class PhoneIntentRequest
    {
        /// <summary>Gets or sets the pending request to be consumed by the main page.</summary>
        public static PhoneIntentRequest Pending { get; set; }

        /// <summary>Gets or sets the phone number to pre-fill in the dialer numpad, or match in call history when <see cref="OpenHistory"/> is true.</summary>
        public string PhoneNumber { get; set; }

        /// <summary>Gets or sets a value indicating whether to open the Call History sub-view instead of the numpad.</summary>
        public bool OpenHistory { get; set; }

        /// <summary>Gets or sets the specific Android CallLog entry ID to scroll to when opening history, if known.</summary>
        public long? CallLogId { get; set; }

        /// <summary>Gets or sets a value indicating whether to scroll to the latest missed call if no specific ID or number matched.</summary>
        public bool PreferMissedCall { get; set; }
    }
}
