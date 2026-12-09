#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using ShareX.HelpersLib.Properties;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ShareX.HelpersLib
{
    public enum NameParserType
    {
        Default,
        Text, // Allows new line
        FileName,
        FilePath,
        URL // URL path encodes
    }

    public class NameParser
    {
        public NameParserType Type { get; private set; }
        public int MaxNameLength { get; set; }
        public int MaxTitleLength { get; set; }
        public int AutoIncrementNumber { get; set; } // %i, %ia, %ib, %iAa, %ix
        public int ImageWidth { get; set; } // %width
        public int ImageHeight { get; set; } // %height
        public string WindowText { get; set; } // %t
        public string ProcessName { get; set; } // %pn
        public TimeZoneInfo CustomTimeZone { get; set; }

        // %rf reads from the local file system and must only be enabled for trusted patterns.
        public bool AllowFileRead { get; set; } = true;

        // If we're trying to preview via TaskSettings or not
        // Used so that %rf throws "File not found" exceptions and brings up a popup on upload
        // But only returns an error message when previewing to avoid popup spam
        public bool IsPreviewMode { get; set; } = false;

        protected NameParser()
        {
        }

        public NameParser(NameParserType nameParserType)
        {
            Type = nameParserType;
        }

        public static string Parse(NameParserType nameParserType, string pattern)
        {
            return new NameParser(nameParserType).Parse(pattern);
        }

        private static bool ContainsChar(StringBuilder sb, char c)
        {
            int len = sb.Length;
            for (int i = 0; i < len; i++)
            {
                if (sb[i] == c) return true;
            }
            return false;
        }

        private static bool ContainsToken(StringBuilder sb, string token)
        {
            int tLen = token.Length;
            int limit = sb.Length - tLen;
            if (limit < 0) return false;
            char first = token[0];
            for (int i = 0; i <= limit; i++)
            {
                if (sb[i] != first) continue;
                int j = 1;
                while (j < tLen && sb[i + j] == token[j]) j++;
                if (j == tLen) return true;
            }
            return false;
        }

        public string Parse(string pattern)
        {
            if (string.IsNullOrEmpty(pattern))
            {
                return "";
            }

            string result;
            if (pattern.IndexOf('%') < 0)
            {
                result = pattern;
            }
            else
            {
                // Use literal "%..." tokens matching CodeMenuEntryFilename instead of referencing its static fields,
                // avoiding 73 cold localized ResourceManager lookups on the first screenshot capture.
                StringBuilder sb = new StringBuilder(pattern);

                if (WindowText != null && ContainsToken(sb, "%t"))
                {
                    string windowText = SanitizeInput(WindowText);

                    if (MaxTitleLength > 0)
                    {
                        windowText = windowText.Truncate(MaxTitleLength);
                    }

                    sb.Replace("%t", windowText);
                }

                if (ProcessName != null && ContainsToken(sb, "%pn"))
                {
                    string processName = SanitizeInput(ProcessName);

                    sb.Replace("%pn", processName);
                }

                if (ContainsChar(sb, '%'))
                {
                    if (ContainsToken(sb, "%width"))
                    {
                        sb.Replace("%width", ImageWidth > 0 ? ImageWidth.ToString() : "");
                    }

                    if (ContainsToken(sb, "%height"))
                    {
                        sb.Replace("%height", ImageHeight > 0 ? ImageHeight.ToString() : "");
                    }
                }

                if (ContainsChar(sb, '%'))
                {
                    bool hasDate = false;
                    DateTime dt = default;
                    DateTime GetDateTime()
                    {
                        if (!hasDate)
                        {
                            dt = DateTime.Now;
                            if (CustomTimeZone != null)
                            {
                                dt = TimeZoneInfo.ConvertTime(dt, CustomTimeZone);
                            }
                            hasDate = true;
                        }
                        return dt;
                    }

                    if (ContainsToken(sb, "%mon2"))
                        sb.Replace("%mon2", CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(GetDateTime().Month));
                    if (ContainsToken(sb, "%mon"))
                        sb.Replace("%mon", CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(GetDateTime().Month));
                    if (ContainsToken(sb, "%yy"))
                        sb.Replace("%yy", GetDateTime().ToString("yy"));
                    if (ContainsToken(sb, "%y"))
                        sb.Replace("%y", GetDateTime().Year.ToString());
                    if (ContainsToken(sb, "%mo"))
                        sb.Replace("%mo", Helpers.AddZeroes(GetDateTime().Month));
                    if (ContainsToken(sb, "%d"))
                        sb.Replace("%d", Helpers.AddZeroes(GetDateTime().Day));

                    bool hasPm = ContainsToken(sb, "%pm");
                    if (ContainsToken(sb, "%h"))
                    {
                        int hr = GetDateTime().Hour;
                        sb.Replace("%h", hasPm ? Helpers.HourTo12(hr) : Helpers.AddZeroes(hr));
                    }
                    if (ContainsToken(sb, "%mi"))
                        sb.Replace("%mi", Helpers.AddZeroes(GetDateTime().Minute));
                    if (ContainsToken(sb, "%s"))
                        sb.Replace("%s", Helpers.AddZeroes(GetDateTime().Second));
                    if (ContainsToken(sb, "%ms"))
                        sb.Replace("%ms", Helpers.AddZeroes(GetDateTime().Millisecond, 3));
                    if (ContainsToken(sb, "%wy"))
                        sb.Replace("%wy", GetDateTime().WeekOfYear().ToString());
                    if (ContainsToken(sb, "%w2"))
                        sb.Replace("%w2", CultureInfo.InvariantCulture.DateTimeFormat.GetDayName(GetDateTime().DayOfWeek));
                    if (ContainsToken(sb, "%w"))
                        sb.Replace("%w", CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(GetDateTime().DayOfWeek));
                    if (hasPm)
                        sb.Replace("%pm", GetDateTime().Hour >= 12 ? "PM" : "AM");
                }

                if (ContainsChar(sb, '%'))
                {
                    if (ContainsToken(sb, "%unix"))
                    {
                        sb.Replace("%unix", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
                    }

                    // Every auto-increment token (%i, %ib, %iB, %iAa, %iaA, %ia, %iA, %ix, %iX) starts with "%i".
                    if (ContainsToken(sb, "%i"))
                    {
                        AutoIncrementNumber++;

                        // Base
                        try
                        {
                            if (ContainsToken(sb, "%ib{"))
                            {
                                foreach (Tuple<string, int[]> entry in ListEntryWithValues(sb.ToString(), "%ib", 2))
                                {
                                    sb.Replace(entry.Item1, Helpers.AddZeroes(AutoIncrementNumber.ToBase(entry.Item2[0], Helpers.AlphanumericInverse), entry.Item2[1]));
                                }
                            }
                            if (ContainsToken(sb, "%iB{"))
                            {
                                foreach (Tuple<string, int[]> entry in ListEntryWithValues(sb.ToString(), "%iB", 2))
                                {
                                    sb.Replace(entry.Item1, Helpers.AddZeroes(AutoIncrementNumber.ToBase(entry.Item2[0], Helpers.Alphanumeric), entry.Item2[1]));
                                }
                            }
                        }
                        catch
                        {
                        }

                        // Alphanumeric Dual Case (Base 62)
                        if (ContainsToken(sb, "%iAa"))
                        {
                            if (ContainsToken(sb, "%iAa{"))
                            {
                                foreach (Tuple<string, int> entry in ListEntryWithValue(sb.ToString(), "%iAa"))
                                {
                                    sb.Replace(entry.Item1, Helpers.AddZeroes(AutoIncrementNumber.ToBase(62, Helpers.Alphanumeric), entry.Item2));
                                }
                            }
                            sb.Replace("%iAa", AutoIncrementNumber.ToBase(62, Helpers.Alphanumeric));
                        }

                        // Alphanumeric Dual Case (Base 62)
                        if (ContainsToken(sb, "%iaA"))
                        {
                            if (ContainsToken(sb, "%iaA{"))
                            {
                                foreach (Tuple<string, int> entry in ListEntryWithValue(sb.ToString(), "%iaA"))
                                {
                                    sb.Replace(entry.Item1, Helpers.AddZeroes(AutoIncrementNumber.ToBase(62, Helpers.AlphanumericInverse), entry.Item2));
                                }
                            }
                            sb.Replace("%iaA", AutoIncrementNumber.ToBase(62, Helpers.AlphanumericInverse));
                        }

                        // Alphanumeric Single Case (Base 36)
                        if (ContainsToken(sb, "%ia"))
                        {
                            if (ContainsToken(sb, "%ia{"))
                            {
                                foreach (Tuple<string, int> entry in ListEntryWithValue(sb.ToString(), "%ia"))
                                {
                                    sb.Replace(entry.Item1, Helpers.AddZeroes(AutoIncrementNumber.ToBase(36, Helpers.Alphanumeric), entry.Item2).ToLowerInvariant());
                                }
                            }
                            sb.Replace("%ia", AutoIncrementNumber.ToBase(36, Helpers.Alphanumeric).ToLowerInvariant());
                        }

                        // Alphanumeric Single Case Capital (Base 36)
                        if (ContainsToken(sb, "%iA"))
                        {
                            if (ContainsToken(sb, "%iA{"))
                            {
                                foreach (Tuple<string, int> entry in ListEntryWithValue(sb.ToString(), "%iA"))
                                {
                                    sb.Replace(entry.Item1, Helpers.AddZeroes(AutoIncrementNumber.ToBase(36, Helpers.Alphanumeric), entry.Item2).ToUpperInvariant());
                                }
                            }
                            sb.Replace("%iA", AutoIncrementNumber.ToBase(36, Helpers.Alphanumeric).ToUpperInvariant());
                        }

                        // Hexadecimal (Base 16)
                        if (ContainsToken(sb, "%ix"))
                        {
                            if (ContainsToken(sb, "%ix{"))
                            {
                                foreach (Tuple<string, int> entry in ListEntryWithValue(sb.ToString(), "%ix"))
                                {
                                    sb.Replace(entry.Item1, AutoIncrementNumber.ToString("x" + entry.Item2.ToString()));
                                }
                            }
                            sb.Replace("%ix", AutoIncrementNumber.ToString("x"));
                        }

                        // Hexadecimal Capital (Base 16)
                        if (ContainsToken(sb, "%iX"))
                        {
                            if (ContainsToken(sb, "%iX{"))
                            {
                                foreach (Tuple<string, int> entry in ListEntryWithValue(sb.ToString(), "%iX"))
                                {
                                    sb.Replace(entry.Item1, AutoIncrementNumber.ToString("X" + entry.Item2.ToString()));
                                }
                            }
                            sb.Replace("%iX", AutoIncrementNumber.ToString("X"));
                        }

                        // Number (Base 10)
                        if (ContainsToken(sb, "%i"))
                        {
                            if (ContainsToken(sb, "%i{"))
                            {
                                foreach (Tuple<string, int> entry in ListEntryWithValue(sb.ToString(), "%i"))
                                {
                                    sb.Replace(entry.Item1, AutoIncrementNumber.ToString("d" + entry.Item2.ToString()));
                                }
                            }
                            sb.Replace("%i", AutoIncrementNumber.ToString("d"));
                        }
                    }

                    if (ContainsToken(sb, "%un"))
                        sb.Replace("%un", Environment.UserName);
                    if (ContainsToken(sb, "%uln"))
                        sb.Replace("%uln", Environment.UserDomainName);
                    if (ContainsToken(sb, "%cn"))
                        sb.Replace("%cn", Environment.MachineName);

                    if (Type == NameParserType.Text && ContainsToken(sb, "%n"))
                    {
                        sb.Replace("%n", Environment.NewLine);
                    }
                }

                result = sb.ToString();

                if (result.IndexOf('%') >= 0)
                {
                    if (result.Contains("%r", StringComparison.Ordinal))
                    {
                        if (result.Contains("%radjective", StringComparison.Ordinal))
                        {
                            result = result.ReplaceAll("%radjective",
                                () => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(Helpers.GetRandomLine(Resources.adjectives)));
                        }
                        if (result.Contains("%ranimal", StringComparison.Ordinal))
                        {
                            result = result.ReplaceAll("%ranimal",
                                () => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(Helpers.GetRandomLine(Resources.animals)));
                        }
                        if (result.Contains("%rf{", StringComparison.Ordinal))
                        {
                            foreach (Tuple<string, string> entry in ListEntryWithArgument(result, "%rf"))
                            {
                                if (!AllowFileRead)
                                {
                                    result = result.Replace(entry.Item1, "");
                                    continue;
                                }

                                result = result.ReplaceAll(entry.Item1, () =>
                                {
                                    try
                                    {
                                        string path = entry.Item2;

                                        if (FileHelpers.IsTextFile(path))
                                        {
                                            return Helpers.GetRandomLineFromFile(path);
                                        }
                                        else
                                        {
                                            throw new Exception(Localization.Strings.NameParser_Valid_text_file_required);
                                        }
                                    }
                                    catch (Exception e) when (IsPreviewMode)
                                    {
                                        return e.Message;
                                    }
                                });
                            }
                        }

                        if (result.Contains("%rna{", StringComparison.Ordinal))
                        {
                            foreach (Tuple<string, int> entry in ListEntryWithValue(result, "%rna"))
                            {
                                result = result.ReplaceAll(entry.Item1, () => Helpers.RepeatGenerator(entry.Item2, () => Helpers.GetRandomChar(Helpers.Base56).ToString()));
                            }
                        }

                        if (result.Contains("%rn{", StringComparison.Ordinal))
                        {
                            foreach (Tuple<string, int> entry in ListEntryWithValue(result, "%rn"))
                            {
                                result = result.ReplaceAll(entry.Item1, () => Helpers.RepeatGenerator(entry.Item2, () => Helpers.GetRandomChar(Helpers.Numbers).ToString()));
                            }
                        }

                        if (result.Contains("%ra{", StringComparison.Ordinal))
                        {
                            foreach (Tuple<string, int> entry in ListEntryWithValue(result, "%ra"))
                            {
                                result = result.ReplaceAll(entry.Item1, () => Helpers.RepeatGenerator(entry.Item2, () => Helpers.GetRandomChar(Helpers.Alphanumeric).ToString()));
                            }
                        }

                        if (result.Contains("%rx{", StringComparison.Ordinal))
                        {
                            foreach (Tuple<string, int> entry in ListEntryWithValue(result, "%rx"))
                            {
                                result = result.ReplaceAll(entry.Item1, () => Helpers.RepeatGenerator(entry.Item2, () => Helpers.GetRandomChar(Helpers.Hexadecimal.ToLowerInvariant()).ToString()));
                            }
                        }

                        if (result.Contains("%rX{", StringComparison.Ordinal))
                        {
                            foreach (Tuple<string, int> entry in ListEntryWithValue(result, "%rX"))
                            {
                                result = result.ReplaceAll(entry.Item1, () => Helpers.RepeatGenerator(entry.Item2, () => Helpers.GetRandomChar(Helpers.Hexadecimal.ToUpperInvariant()).ToString()));
                            }
                        }

                        if (result.Contains("%remoji{", StringComparison.Ordinal))
                        {
                            foreach (Tuple<string, int> entry in ListEntryWithValue(result, "%remoji"))
                            {
                                result = result.ReplaceAll(entry.Item1, () => Helpers.RepeatGenerator(entry.Item2, () => RandomCrypto.Pick(Emoji.Emojis)));
                            }
                        }

                        if (result.Contains("%rna", StringComparison.Ordinal))
                            result = result.ReplaceAll("%rna", () => Helpers.GetRandomChar(Helpers.Base56).ToString());
                        if (result.Contains("%rn", StringComparison.Ordinal))
                            result = result.ReplaceAll("%rn", () => Helpers.GetRandomChar(Helpers.Numbers).ToString());
                        if (result.Contains("%ra", StringComparison.Ordinal))
                            result = result.ReplaceAll("%ra", () => Helpers.GetRandomChar(Helpers.Alphanumeric).ToString());
                        if (result.Contains("%rx", StringComparison.Ordinal))
                            result = result.ReplaceAll("%rx", () => Helpers.GetRandomChar(Helpers.Hexadecimal.ToLowerInvariant()).ToString());
                        if (result.Contains("%rX", StringComparison.Ordinal))
                            result = result.ReplaceAll("%rX", () => Helpers.GetRandomChar(Helpers.Hexadecimal.ToUpperInvariant()).ToString());
                        if (result.Contains("%remoji", StringComparison.Ordinal))
                            result = result.ReplaceAll("%remoji", () => RandomCrypto.Pick(Emoji.Emojis));
                    }

                    if (result.Contains("%guid", StringComparison.Ordinal))
                        result = result.ReplaceAll("%guid", () => Guid.NewGuid().ToString().ToLowerInvariant());
                    if (result.Contains("%GUID", StringComparison.Ordinal))
                        result = result.ReplaceAll("%GUID", () => Guid.NewGuid().ToString().ToUpperInvariant());
                }
            }

            if (Type == NameParserType.FileName)
            {
                result = FileHelpers.SanitizeFileName(result);
            }
            else if (Type == NameParserType.FilePath)
            {
                result = FileHelpers.SanitizePath(result);
            }
            else if (Type == NameParserType.URL)
            {
                result = Helpers.GetValidURL(result);
            }

            if (MaxNameLength > 0)
            {
                result = result.Truncate(MaxNameLength);
            }

            return result;
        }

        private string SanitizeInput(string input)
        {
            input = input.Trim().Replace(' ', '_');

            if (Type == NameParserType.FileName || Type == NameParserType.FilePath)
            {
                input = FileHelpers.SanitizeFileName(input);
            }

            return input;
        }

        private IEnumerable<Tuple<string, string[]>> ListEntryWithArguments(string text, string entry, int elements)
        {
            foreach (Tuple<string, string> o in text.ForEachBetween(entry + "{", "}"))
            {
                string[] s = o.Item2.Split(',');
                if (elements > s.Length)
                {
                    Array.Resize(ref s, elements);
                }
                yield return new Tuple<string, string[]>(o.Item1, s);
            }
        }

        private IEnumerable<Tuple<string, string>> ListEntryWithArgument(string text, string entry)
        {
            foreach (Tuple<string, string[]> o in ListEntryWithArguments(text, entry, 1))
            {
                yield return new Tuple<string, string>(o.Item1, o.Item2[0]);
            }
        }

        private IEnumerable<Tuple<string, int[]>> ListEntryWithValues(string text, string entry, int elements)
        {
            foreach (Tuple<string, string[]> o in ListEntryWithArguments(text, entry, elements))
            {
                int[] a = new int[o.Item2.Length];
                for (int i = o.Item2.Length - 1; i >= 0; --i)
                {
                    if (int.TryParse(o.Item2[i], out int n))
                    {
                        a[i] = n;
                    }
                }
                yield return new Tuple<string, int[]>(o.Item1, a);
            }
        }

        private IEnumerable<Tuple<string, int>> ListEntryWithValue(string text, string entry)
        {
            foreach (Tuple<string, int[]> o in ListEntryWithValues(text, entry, 1))
            {
                yield return new Tuple<string, int>(o.Item1, o.Item2[0]);
            }
        }
    }
}
