// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System.Xml.Serialization;

namespace SilentNotes.Models
{
    /// <summary>
    /// A user-defined note template stored in the device settings, beside the built-in templates.
    /// The HTML pattern may contain <c>{date}</c>, <c>{datetime}</c>, and <c>{day}</c>.
    /// </summary>
    public class CustomNoteTemplateModel
    {
        /// <summary>Gets or sets the stable id. Custom ids use the <c>custom_</c> prefix.</summary>
        [XmlAttribute(AttributeName = "id")]
        public string Id { get; set; }

        /// <summary>Gets or sets the display name.</summary>
        [XmlElement("name")]
        public string Name { get; set; }

        /// <summary>Gets or sets the short description shown in the template picker.</summary>
        [XmlElement("description")]
        public string Description { get; set; }

        /// <summary>Gets or sets the note type created when this template starts a new note.</summary>
        [XmlElement("note_type")]
        public NoteType NoteType { get; set; }

        /// <summary>Gets or sets an optional tag applied when the template is used.</summary>
        [XmlElement("default_tag")]
        public string DefaultTag { get; set; }

        /// <summary>Gets or sets the HTML pattern inserted into the note.</summary>
        [XmlElement("html_pattern")]
        public string HtmlPattern { get; set; }
    }
}
