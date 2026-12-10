using System.Globalization;
using System.Text;

namespace GVFS.Common
{
    public static class DisplayString
    {
        public static string Escape(string value)
        {
            if (value == null) { return null; }
            StringBuilder escaped = null;
            for (int i = 0; i < value.Length; i++)
            {
                char character = value[i];
                if (char.IsControl(character) || CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.Format)
                {
                    escaped ??= new StringBuilder(value, 0, i, value.Length + 16);
                    escaped.Append("\\u").Append(((int)character).ToString("X4"));
                }
                else
                {
                    escaped?.Append(character);
                }
            }

            return escaped?.ToString() ?? value;
        }
    }
}
