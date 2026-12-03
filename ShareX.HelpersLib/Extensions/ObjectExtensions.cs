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

// Source: https://github.com/Burtsev-Alexey/net-object-deep-copy

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;

namespace ShareX.HelpersLib
{
    public static class ObjectExtensions
    {
        private static readonly MethodInfo CloneMethod = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance);

        private static readonly Func<object, object> Clone = CloneMethod.CreateDelegate<Func<object, object>>();
        private static readonly ConcurrentDictionary<Type, FieldInfo[]> FieldsToCopy = new();
        private static readonly ConcurrentDictionary<Type, bool> ShallowCopySafeCache = new();

        private static bool IsImmutable(Type type) => ShallowCopySafeCache.GetOrAdd(type, ComputeIsShallowCopySafe);

        private static bool ComputeIsShallowCopySafe(Type type)
        {
            if (type.IsPrimitive() || type.IsEnum ||
                type == typeof(decimal) || type == typeof(Guid) || type == typeof(DateTime) ||
                type == typeof(DateTimeOffset) || type == typeof(TimeSpan))
            {
                return true;
            }

            // Pure value types containing only immutable/shallow-safe fields (Color, Point, Size, Rectangle, SKColor, etc.)
            // are already copied by value during MemberwiseClone and do not need boxing/recursive cloning.
            if (!type.IsValueType)
            {
                return false;
            }

            foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.FieldType == type) continue;
                if (!ComputeIsShallowCopySafe(field.FieldType)) return false;
            }

            return true;
        }

        public static bool IsPrimitive(this Type type)
        {
            if (type == typeof(string)) return true;
            return type.IsValueType && type.IsPrimitive;
        }

        public static object Copy(this object originalObject)
        {
            return InternalCopy(originalObject, new Dictionary<object, object>(System.Collections.Generic.ReferenceEqualityComparer.Instance));
        }

        private static object InternalCopy(object originalObject, IDictionary<object, object> visited)
        {
            if (originalObject == null) return null;
            Type typeToReflect = originalObject.GetType();
            if (IsImmutable(typeToReflect)) return originalObject;
            if (visited.TryGetValue(originalObject, out object existing)) return existing;
            if (typeof(Delegate).IsAssignableFrom(typeToReflect)) return null;
            object cloneObject = Clone(originalObject);
            // Register before copying array elements so arrays that reference themselves don't recurse forever.
            visited.Add(originalObject, cloneObject);
            if (typeToReflect.IsArray)
            {
                Type arrayType = typeToReflect.GetElementType();
                if (!IsImmutable(arrayType))
                {
                    Array clonedArray = (Array)cloneObject;
                    clonedArray.ForEach((array, indices) => array.SetValue(InternalCopy(clonedArray.GetValue(indices), visited), indices));
                }
            }
            else
            {
                foreach (FieldInfo field in FieldsToCopy.GetOrAdd(typeToReflect, GetFieldsToCopy))
                {
                    object value = field.GetValue(originalObject);
                    if (value != null) field.SetValue(cloneObject, InternalCopy(value, visited));
                }
            }
            return cloneObject;
        }

        private static FieldInfo[] GetFieldsToCopy(Type type)
        {
            List<FieldInfo> fields = new();
            for (; type != null; type = type.BaseType)
            {
                foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (!IsImmutable(field.FieldType)) fields.Add(field);
                }
            }
            return fields.ToArray();
        }

        public static T Copy<T>(this T original)
        {
            return (T)Copy((object)original);
        }
    }

    public class ReferenceEqualityComparer : EqualityComparer<object>
    {
        public override bool Equals(object x, object y)
        {
            return ReferenceEquals(x, y);
        }

        public override int GetHashCode(object obj)
        {
            if (obj == null) return 0;
            return obj.GetHashCode();
        }
    }

    public static class ArrayExtensions
    {
        public static void ForEach(this Array array, Action<Array, int[]> action)
        {
            if (array.LongLength == 0) return;
            ArrayTraverse walker = new ArrayTraverse(array);
            do action(array, walker.Position);
            while (walker.Step());
        }
    }

    internal class ArrayTraverse
    {
        public int[] Position;
        private int[] maxLengths;

        public ArrayTraverse(Array array)
        {
            maxLengths = new int[array.Rank];
            for (int i = 0; i < array.Rank; ++i)
            {
                maxLengths[i] = array.GetLength(i) - 1;
            }
            Position = new int[array.Rank];
        }

        public bool Step()
        {
            for (int i = 0; i < Position.Length; ++i)
            {
                if (Position[i] < maxLengths[i])
                {
                    Position[i]++;
                    for (int j = 0; j < i; j++)
                    {
                        Position[j] = 0;
                    }
                    return true;
                }
            }
            return false;
        }
    }
}