using System.IO;

namespace VideoCombinerGUI
{
    /// <summary>
    /// Output container choices offered in the save dialog.
    /// </summary>
    public static class OutputFormat
    {
        public const string FallbackExtension = ".mp4";

        public static readonly IReadOnlyList<(string Extension, string Label)> SupportedOutputFormats =
        [
            (".mp4", "MP4"),
            (".mov", "MOV"),
            (".mkv", "MKV"),
            (".avi", "AVI"),
            (".webm", "WebM"),
        ];

        public static string BuildSaveDialogFilter()
        {
            var parts = SupportedOutputFormats.Select(f => $"{f.Label} files (*{f.Extension})|*{f.Extension}");
            return string.Join("|", parts) + "|All files (*.*)|*.*";
        }

        /// <summary>
        /// Returns the inputs' shared extension when they all have the same supported one; otherwise MP4.
        /// </summary>
        public static string GetDefaultExtension(IEnumerable<string> inputs)
        {
            var extensions = inputs
                .Select(f => Path.GetExtension(f).ToLowerInvariant())
                .Distinct()
                .ToList();

            if (extensions.Count == 1 && SupportedOutputFormats.Any(f => f.Extension == extensions[0]))
                return extensions[0];

            return FallbackExtension;
        }

        /// <summary>
        /// 1-based index of the extension's entry in <see cref="BuildSaveDialogFilter"/>.
        /// </summary>
        public static int GetFilterIndex(string extension)
        {
            var ext = extension.ToLowerInvariant();
            for (var i = 0; i < SupportedOutputFormats.Count; i++)
            {
                if (SupportedOutputFormats[i].Extension == ext) return i + 1;
            }
            return 1;
        }
    }
}
