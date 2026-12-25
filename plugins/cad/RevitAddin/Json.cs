using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace RevitAddin
{
    internal static class Json
    {
        public static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer
        {
            MaxJsonLength = int.MaxValue,
            RecursionLimit = 200
        };

        public static Dictionary<string, object> ParseObject(string json)
        {
            return Serializer.Deserialize<Dictionary<string, object>>(json);
        }

        public static string Serialize(object o)
        {
            return Serializer.Serialize(o);
        }

        public static object[] Arr(object o)
        {
            if (o == null) return null;
            var arr = o as object[];
            if (arr != null) return arr;
            var list = o as System.Collections.ArrayList;
            if (list != null) return list.ToArray();
            return null;
        }

        public static double Num(Dictionary<string, object> d, string key, double def)
        {
            return Num(Get(d, key), def);
        }

        public static double Num(object o, double def)
        {
            if (o == null) return def;
            try
            {
                if (o is string) return double.Parse((string)o, CultureInfo.InvariantCulture);
                return Convert.ToDouble(o, CultureInfo.InvariantCulture);
            }
            catch { return def; }
        }

        public static double[] NumArr(Dictionary<string, object> d, string key, int minLen)
        {
            var arr = Arr(Get(d, key));
            if (arr == null || arr.Length < minLen) return null;
            var r = new double[arr.Length];
            for (int i = 0; i < arr.Length; i++) r[i] = Num(arr[i], 0);
            return r;
        }

        public static string Str(Dictionary<string, object> d, string key, string def)
        {
            var o = Get(d, key);
            if (o == null) return def;
            return Convert.ToString(o, CultureInfo.InvariantCulture);
        }

        public static bool Bool(Dictionary<string, object> d, string key, bool def)
        {
            var o = Get(d, key);
            if (o == null) return def;
            if (o is bool) return (bool)o;
            bool b;
            if (bool.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), out b)) return b;
            return def;
        }

        public static object Get(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            return d.TryGetValue(key, out v) ? v : null;
        }
    }
}
