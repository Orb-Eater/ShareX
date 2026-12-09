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

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Resources;

namespace ShareX.HelpersLib
{
    public static class EnumExtensions
    {
        public const string HotkeyType_Category_Upload = "Upload";
        public const string HotkeyType_Category_ScreenCapture = "ScreenCapture";
        public const string HotkeyType_Category_ScreenRecord = "ScreenRecord";
        public const string HotkeyType_Category_Tools = "Tools";
        public const string HotkeyType_Category_Other = "Other";

        public static string GetDescription(this Enum value)
        {
            FieldInfo fi = value.GetType().GetField(value.ToString());

            if (fi != null)
            {
                DescriptionAttribute[] attributes = (DescriptionAttribute[])fi.GetCustomAttributes(typeof(DescriptionAttribute), false);

                if (attributes.Length > 0)
                {
                    return attributes[0].Description;
                }
            }

            return value.ToString();
        }

        public static string GetFileExtension(this EImageFormat format)
        {
            return format switch
            {
                EImageFormat.JPEG => "jpg",
                EImageFormat.WEBP => "webp",
                EImageFormat.GIF => "gif",
                EImageFormat.BMP => "bmp",
                _ => "png"
            };
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Culture, Enum Value), string> LocalizedDescriptionCache = new();

        public static string GetLocalizedDescription(this Enum value)
        {
            return value.GetLocalizedDescription(System.Globalization.CultureInfo.CurrentUICulture);
        }

        public static string GetLocalizedDescription(this Enum value, System.Globalization.CultureInfo culture)
        {
            culture ??= System.Globalization.CultureInfo.CurrentUICulture;
            return LocalizedDescriptionCache.GetOrAdd((culture.Name, value),
                static (key, c) => key.Value.GetLocalizedDescription(Localization.Strings.ResourceManager, c),
                culture);
        }

        public static string GetLocalizedDescription(this Enum value, ResourceManager resourceManager)
        {
            return value.GetLocalizedDescription(resourceManager, null);
        }

        public static string GetLocalizedDescription(this Enum value, ResourceManager resourceManager, System.Globalization.CultureInfo culture)
        {
            string resourceName = value.GetType().Name + "_" + value;
            string description = culture != null
                ? resourceManager.GetString(resourceName, culture)
                : resourceManager.GetString(resourceName);

            if (string.IsNullOrEmpty(description))
            {
                description = value.GetDescription();
            }

            return description;
        }

        public static string GetLocalizedCategory(this Enum value)
        {
            return value.GetLocalizedCategory(Localization.Strings.ResourceManager);
        }

        public static string GetLocalizedCategory(this Enum value, ResourceManager resourceManager)
        {
            string category = null;

            FieldInfo fi = value.GetType().GetField(value.ToString());

            if (fi != null)
            {
                CategoryAttribute[] attributes = (CategoryAttribute[])fi.GetCustomAttributes(typeof(CategoryAttribute), false);

                if (attributes.Length > 0)
                {
                    string resourceName = $"{value.GetType().Name}_Category_{attributes[0].Category}";
                    category = resourceManager.GetString(resourceName);
                }
            }

            return category;
        }

        public static int GetIndex(this Enum value)
        {
            Array values = Enum.GetValues(value.GetType());
            return Array.IndexOf(values, value);
        }

        public static IEnumerable<T> GetFlags<T>(this T value) where T : Enum
        {
            return Helpers.GetEnums<T>().Where(x => Convert.ToUInt64(x) != 0 && value.HasFlag(x));
        }

        public static bool HasFlag<T>(this Enum value, params T[] flags)
        {
            if (flags == null) throw new ArgumentNullException(nameof(flags));
            if (flags.Length == 0) throw new InvalidOperationException("Sequence contains no elements");

            ulong keysVal = Convert.ToUInt64(value);
            ulong flagVal = 0;
            for (int i = 0; i < flags.Length; i++)
            {
                flagVal |= Convert.ToUInt64(flags[i]);
            }
            return (keysVal & flagVal) == flagVal;
        }

        public static bool HasFlagAny<T>(this Enum value, params T[] flags)
        {
            if (flags == null) throw new ArgumentNullException(nameof(flags));
            if (flags.Length == 0) return false;

            ulong keysVal = Convert.ToUInt64(value);
            for (int i = 0; i < flags.Length; i++)
            {
                ulong flagVal = Convert.ToUInt64(flags[i]);
                if ((keysVal & flagVal) == flagVal)
                {
                    return true;
                }
            }
            return false;
        }

        public static T Add<T>(this Enum value, params T[] flags)
        {
            if (flags == null) throw new ArgumentNullException(nameof(flags));

            ulong flagVal = Convert.ToUInt64(value);
            for (int i = 0; i < flags.Length; i++)
            {
                flagVal |= Convert.ToUInt64(flags[i]);
            }
            return (T)Enum.ToObject(typeof(T), flagVal);
        }

        public static T Remove<T>(this Enum value, params T[] flags)
        {
            if (flags == null) throw new ArgumentNullException(nameof(flags));
            if (flags.Length == 0) throw new InvalidOperationException("Sequence contains no elements");

            ulong keysVal = Convert.ToUInt64(value);
            ulong flagVal = 0;
            for (int i = 0; i < flags.Length; i++)
            {
                flagVal |= Convert.ToUInt64(flags[i]);
            }
            return (T)Enum.ToObject(typeof(T), keysVal & ~flagVal);
        }

        public static T Swap<T>(this Enum value, params T[] flags)
        {
            if (flags == null) throw new ArgumentNullException(nameof(flags));
            if (flags.Length == 0) throw new InvalidOperationException("Sequence contains no elements");

            ulong keysVal = Convert.ToUInt64(value);
            ulong flagVal = 0;
            for (int i = 0; i < flags.Length; i++)
            {
                flagVal |= Convert.ToUInt64(flags[i]);
            }
            return (T)Enum.ToObject(typeof(T), keysVal ^ flagVal);
        }

        public static T Next<T>(this Enum value)
        {
            Array values = Enum.GetValues(value.GetType());
            int i = Array.IndexOf(values, value) + 1;
            return i == values.Length ? (T)values.GetValue(0) : (T)values.GetValue(i);
        }

        public static T Previous<T>(this Enum value)
        {
            Array values = Enum.GetValues(value.GetType());
            int i = Array.IndexOf(values, value) - 1;
            return i == -1 ? (T)values.GetValue(values.Length - 1) : (T)values.GetValue(i);
        }
    }
}
