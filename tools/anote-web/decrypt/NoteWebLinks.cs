using System.Text.RegularExpressions;

namespace AnoteDecrypt
{
    /// <summary>
    /// Same link rules as <c>NoteBacklinkFinder</c>: <c>anote://note/…</c> and <c>[[Title]]</c>.
    /// Bookmark shorthands are not note backlinks.
    /// </summary>
    static class NoteWebLinks
    {
        private static readonly Regex InlineNoteLinkRegex = new Regex(
            @"\[\[([^\[\]\r\n]{1,200})\]\]",
            RegexOptions.Compiled);

        public static bool LinksTo(string html, Guid targetId, string targetTitle)
        {
            if (targetId == Guid.Empty || string.IsNullOrEmpty(html))
                return false;

            string compact = "anote://note/" + targetId.ToString("N");
            string dashed = "anote://note/" + targetId.ToString("D");
            if (html.IndexOf(compact, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (html.IndexOf(dashed, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (string.IsNullOrWhiteSpace(targetTitle) || html.IndexOf("[[", StringComparison.Ordinal) < 0)
                return false;

            foreach (Match match in InlineNoteLinkRegex.Matches(html))
            {
                string candidate = match.Groups[1].Value.Trim();
                if (candidate.StartsWith("bookmark:", StringComparison.OrdinalIgnoreCase)
                    || candidate.StartsWith("b:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(candidate, targetTitle.Trim(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
