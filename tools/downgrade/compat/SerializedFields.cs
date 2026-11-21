using System.Collections.Generic;
using UnityEngine;

// References to objects of a generic class (FlagSetting's List<GameFlagBase<bool>>, ItemDataOverview's
// GameFlagBase<string>): Unity 2018.2 serializes no field of a generic type, so the rewriter
// (rewriter/GenericFields.cs) gives each a serialized stand-in of UnityEngine.Object under its name, and the class's
// serialization callbacks convert between the two with these.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class SerializedFields
    {
        public static T Cast<T>(Object value) where T : class
        {
            return value as T;
        }

        public static Object FromObject<T>(T value) where T : class
        {
            return value as Object;
        }

        public static List<T> ToList<T>(List<Object> values) where T : class
        {
            if (values == null) return null;
            var list = new List<T>(values.Count);
            foreach (Object value in values) list.Add(value as T);
            return list;
        }

        public static List<Object> FromList<T>(List<T> values) where T : class
        {
            if (values == null) return null;
            var list = new List<Object>(values.Count);
            foreach (T value in values) list.Add(value as Object);
            return list;
        }

        public static T[] ToArray<T>(Object[] values) where T : class
        {
            if (values == null) return null;
            var array = new T[values.Length];
            for (int i = 0; i < values.Length; i++) array[i] = values[i] as T;
            return array;
        }

        public static Object[] FromArray<T>(T[] values) where T : class
        {
            if (values == null) return null;
            var array = new Object[values.Length];
            for (int i = 0; i < values.Length; i++) array[i] = values[i] as Object;
            return array;
        }
    }
}
