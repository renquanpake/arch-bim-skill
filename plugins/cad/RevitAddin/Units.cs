using System;
using System.Collections.Generic;

namespace RevitAddin
{
    /// <summary>
    /// 单位自适应：CAD 侧请求既可能用毫米，也可能用米（三层楼请求即为米）。
    /// 识别方式：对所有长度类字段取最大绝对值，&lt;=100 视为米（×1000），否则视为毫米；
    /// 可用环境变量 REVITJSON_UNIT_SCALE 强制指定（单位：mm/单位）。
    /// 角度类字段（angle/rotation）不参与缩放。
    /// </summary>
    internal static class Units
    {
        private static readonly HashSet<string> LengthKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "start", "end", "basePoint", "position", "insertPoint", "points", "outline",
            "length", "width", "depth", "height", "thickness", "elevation", "sill", "sillHeight",
            "offset", "startX", "overhang", "center", "x", "y"
        };

        public static double DetectScale(Dictionary<string, object> request)
        {
            string env = Environment.GetEnvironmentVariable("REVITJSON_UNIT_SCALE");
            double forced;
            if (!string.IsNullOrEmpty(env) && double.TryParse(env, out forced) && forced > 0) return forced;

            double max = 0;
            Scan(Json.Get(request, "elements"), null, ref max);
            Config.Log("单位探测: 最大长度值=" + max);
            if (max <= 0) return 1.0;
            return max <= 100 ? 1000.0 : 1.0;
        }

        private static void Scan(object node, string key, ref double max)
        {
            var dict = node as Dictionary<string, object>;
            if (dict != null)
            {
                foreach (var kv in dict) Scan(kv.Value, kv.Key, ref max);
                return;
            }
            var list = node as System.Collections.IList;
            if (list != null)
            {
                foreach (var v in list) Scan(v, key, ref max);
                return;
            }
            if (key != null && LengthKeys.Contains(key))
            {
                double d = Json.Num(node, 0);
                if (Math.Abs(d) > max) max = Math.Abs(d);
            }
        }

        public static void ApplyScale(Dictionary<string, object> dict, double factor)
        {
            if (factor == 1.0) return;
            foreach (var k in new List<string>(dict.Keys)) dict[k] = ScaleValue(dict[k], k, factor);
        }

        private static object ScaleValue(object node, string key, double factor)
        {
            bool isLen = key != null && LengthKeys.Contains(key);
            var dict = node as Dictionary<string, object>;
            if (dict != null) { ApplyScale(dict, factor); return dict; }
            var list = node as System.Collections.IList;
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (isLen && !(list[i] is System.Collections.IList)) list[i] = Json.Num(list[i], 0) * factor;
                    else list[i] = ScaleValue(list[i], key, factor);
                }
                return list;
            }
            if (isLen) return Json.Num(node, 0) * factor;
            return node;
        }
    }
}