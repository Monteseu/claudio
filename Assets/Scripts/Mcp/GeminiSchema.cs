using Claudio.Json;

namespace Claudio.Mcp
{
    /// <summary>
    /// Converts an MCP tool's JSON-Schema (lowercase types, arbitrary keywords) into the
    /// OpenAPI-subset schema Gemini accepts for function declarations: UPPERCASE type names
    /// and only the supported keywords. Unsupported constructs are dropped so the API doesn't
    /// reject the request.
    /// </summary>
    public static class GeminiSchema
    {
        public static JObject Convert(JNode schema)
        {
            var obj = schema as JObject;
            if (obj == null) return new JObject().Set("type", "OBJECT");
            return ConvertNode(obj);
        }

        private static JObject ConvertNode(JObject node)
        {
            var outp = new JObject();

            string type = MapType(node["type"].AsString(null), node);
            outp.Set("type", type);

            if (node["description"] is JString) outp.Set("description", node["description"].AsString(""));

            if (node["enum"] is JArray en)
            {
                var arr = new JArray();
                for (int i = 0; i < en.Count; i++) arr.Add(new JString(en[i].AsString("")));
                outp.Set("enum", arr);
            }

            if (type == "OBJECT")
            {
                var props = node["properties"] as JObject;
                var outProps = new JObject();
                if (props != null)
                    foreach (var key in props.Keys)
                    {
                        var child = props[key] as JObject;
                        if (child != null) outProps.Set(key, ConvertNode(child));
                    }
                outp.Set("properties", outProps);

                if (node["required"] is JArray req)
                {
                    var arr = new JArray();
                    for (int i = 0; i < req.Count; i++) arr.Add(new JString(req[i].AsString("")));
                    if (arr.Count > 0) outp.Set("required", arr);
                }
            }
            else if (type == "ARRAY")
            {
                var items = node["items"] as JObject;
                outp.Set("items", items != null ? ConvertNode(items) : new JObject().Set("type", "STRING"));
            }

            return outp;
        }

        private static string MapType(string jsonType, JObject node)
        {
            switch (jsonType)
            {
                case "object": return "OBJECT";
                case "array": return "ARRAY";
                case "string": return "STRING";
                case "integer": return "INTEGER";
                case "number": return "NUMBER";
                case "boolean": return "BOOLEAN";
                default:
                    // No usable type — infer from shape, else fall back to STRING.
                    if (node["properties"] is JObject) return "OBJECT";
                    if (node["items"] is JObject) return "ARRAY";
                    return "STRING";
            }
        }
    }
}
