namespace SilentNotes.Models
{
    /// <summary>
    /// Stand-in for the full settings model. Note construction only needs the default color,
    /// and compiling every settings dependency into the desktop companion is unnecessary.
    /// </summary>
    public class SettingsModel
    {
        /// <summary>The default color for a new note. Matches the application settings.</summary>
        public const string StartDefaultNoteColorHex = "#000000";
    }
}
