using System;

namespace ZonderqOS.Web
{
    /// <summary>
    /// Guesses the kind of a downloaded body when the server sends no Content-Type.
    /// The browser then shows a page, plain text or an error instead of parsing a
    /// binary file as HTML.
    /// </summary>
    public static class WebContentSniff
    {
        /// <summary>True when the first bytes look like markup (optional BOM, then '&lt;').</summary>
        public static bool LooksLikeHtml(byte[] data)
        {
            if (data == null)
                return false;
            int n = Math.Min(data.Length, 256);
            int i = 0;
            if (n >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
                i = 3;
            while (i < n && (data[i] == ' ' || data[i] == '\t' || data[i] == '\r' || data[i] == '\n'))
                i++;
            return i < n && data[i] == (byte)'<';
        }

        /// <summary>True when the first bytes look like text: no NUL and few control bytes.</summary>
        public static bool LooksLikeText(byte[] data)
        {
            if (data == null || data.Length == 0)
                return true;
            int n = Math.Min(data.Length, 256);
            int control = 0;
            for (int i = 0; i < n; i++)
            {
                byte b = data[i];
                if (b == 0)
                    return false;
                if (b < 0x20 && b != '\t' && b != '\n' && b != '\r' && b != '\f')
                    control++;
            }
            return control * 50 <= n; // under 2% control bytes
        }
    }
}
