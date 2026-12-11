namespace StealthPDF.Services
{
    /// <summary>
    /// Public links shown in the app. Keep them here so the About dialog, the update check and
    /// any future "Support" entry all agree.
    /// </summary>
    internal static class ProjectLinks
    {
        public const string Website  = "https://stealthpdf.com";
        public const string Source   = "https://github.com/aabhpsy/StealthPDF";
        public const string Releases = "https://github.com/aabhpsy/StealthPDF/releases/latest";

        /// <summary>
        /// Donation page (Ko-fi, GitHub Sponsors, Liberapay or similar). Empty until the maintainer
        /// sets one; while it is empty the About dialog simply hides the "Support the project" link,
        /// so a build never shows a dead link. Donations never unlock features.
        /// </summary>
        public const string Donate = "";
    }
}
