using System;
using System.Runtime.InteropServices;
using System.Threading;
using TextCopy;

namespace SteganographyUnzip
{
    public static partial class ClipboardHelper
    {
        public static string? GetText()
        {
            var text = ClipboardService.GetText();
            return text ?? null;
        }
    }
}
