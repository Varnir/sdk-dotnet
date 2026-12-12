using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Varnir.Sdk
{
    /// <summary>
    /// Reading ledger documents defensively.
    /// </summary>
    /// <remarks>
    /// Ledger state is a document, not a schema. A field can be absent on an
    /// older stream, present-but-null, or a string where a later revision
    /// writes a number. These helpers return a usable default rather than
    /// throwing, so one unexpected field cannot fail a whole balance read —
    /// the amounts are still correct without it, and a caller would rather see
    /// an exact raw balance than an exception.
    /// <para>
    /// This permissiveness stops at the money path: <see cref="Amounts"/> is
    /// strict precisely because a wrong number there is a wrong payment.
    /// </para>
    /// </remarks>
    internal static class Json
    {
        internal static JsonElement Object(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Object
                ? value
                : default;

        internal static IReadOnlyList<JsonElement> Array(JsonElement parent, string name)
        {
            if (parent.ValueKind != JsonValueKind.Object ||
                !parent.TryGetProperty(name, out var value) ||
                value.ValueKind != JsonValueKind.Array)
            {
                return System.Array.Empty<JsonElement>();
            }

            var items = new List<JsonElement>(value.GetArrayLength());
            foreach (var item in value.EnumerateArray()) items.Add(item);
            return items;
        }

        /// <summary>A string property, or null when absent, null or empty.</summary>
        internal static string? Str(JsonElement parent, string name)
        {
            if (parent.ValueKind != JsonValueKind.Object ||
                !parent.TryGetProperty(name, out var value))
            {
                return null;
            }
            var text = AsText(value);
            return string.IsNullOrEmpty(text) ? null : text;
        }

        /// <summary>
        /// A property that is a JSON STRING and non-empty, else null. Unlike
        /// <see cref="Str"/> a number or object is not coerced: the
        /// reference's <c>typeof v === 'string' &amp;&amp; v</c>.
        /// </summary>
        internal static string? StrictStr(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrEmpty(value.GetString())
                ? value.GetString()
                : null;

        /// <summary>Whether the property is a JSON string (empty included).</summary>
        internal static bool IsString(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String;

        /// <summary>An integer property, or 0 when absent or unreadable.</summary>
        internal static int Int(JsonElement parent, string name)
        {
            if (parent.ValueKind != JsonValueKind.Object ||
                !parent.TryGetProperty(name, out var value))
            {
                return 0;
            }

            return value.ValueKind switch
            {
                JsonValueKind.Number => value.TryGetInt32(out var number) ? number : 0,
                // Stakes and decimals have both been written as strings by
                // different revisions of the contracts.
                JsonValueKind.String =>
                    int.TryParse(value.GetString(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
                _ => 0,
            };
        }

        /// <summary>An integer property, or null when absent — distinct from 0.</summary>
        /// <remarks>
        /// Decimals in particular must distinguish "not known" from "zero":
        /// rendering a balance at the wrong scale is wrong by orders of
        /// magnitude, and a balance is exactly the place that must not happen.
        /// </remarks>
        internal static int? NullableInt(JsonElement parent, string name)
        {
            if (parent.ValueKind != JsonValueKind.Object ||
                !parent.TryGetProperty(name, out var value) ||
                value.ValueKind == JsonValueKind.Null ||
                value.ValueKind == JsonValueKind.Undefined)
            {
                return null;
            }

            return value.ValueKind switch
            {
                JsonValueKind.Number => value.TryGetInt32(out var number) ? number : (int?)null,
                JsonValueKind.String =>
                    int.TryParse(value.GetString(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var parsed) ? parsed : (int?)null,
                _ => null,
            };
        }

        /// <summary>The scalar rendered as text, whatever kind it is.</summary>
        internal static string AsText(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            JsonValueKind.Object or JsonValueKind.Array => value.GetRawText(),
            _ => value.ToString(),
        };

        /// <summary>Every string in a string array property.</summary>
        internal static IReadOnlyList<string> StringArray(JsonElement parent, string name)
        {
            var items = Array(parent, name);
            if (items.Count == 0) return System.Array.Empty<string>();

            var strings = new List<string>(items.Count);
            foreach (var item in items)
            {
                var text = AsText(item);
                if (!string.IsNullOrEmpty(text)) strings.Add(text);
            }
            return strings;
        }
    }
}
