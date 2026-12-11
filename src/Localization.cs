using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace SnapHost
{
    /// <summary>
    /// Minimal two-language localisation (Chinese / English).
    /// The language follows the Windows UI language unless the user picked one explicitly
    /// ("auto" | "zh" | "en" in settings.ini).
    /// </summary>
    internal static class L
    {
        /// <summary>True when the UI should speak Chinese.</summary>
        public static bool Chinese = true;

        public static void Init(string mode)
        {
            if (string.Equals(mode, "zh", StringComparison.OrdinalIgnoreCase)) { Chinese = true; return; }
            if (string.Equals(mode, "en", StringComparison.OrdinalIgnoreCase)) { Chinese = false; return; }
            Chinese = IsChineseSystem();
        }

        public static bool IsChineseSystem()
        {
            try
            {
                CultureInfo ui = CultureInfo.CurrentUICulture;
                if (ui != null && ui.TwoLetterISOLanguageName == "zh") return true;

                CultureInfo installed = CultureInfo.InstalledUICulture;
                if (installed != null && installed.TwoLetterISOLanguageName == "zh") return true;

                // 0x04 = LANG_CHINESE (low byte of the Win32 LANGID)
                return (GetUserDefaultUILanguage() & 0xFF) == 0x04;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>Picks the string for the current language.</summary>
        public static string T(string zh, string en)
        {
            return Chinese ? zh : en;
        }

        [DllImport("kernel32")]
        private static extern int GetUserDefaultUILanguage();
    }
}
