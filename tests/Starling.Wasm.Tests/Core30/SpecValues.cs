// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text.Json;

namespace Starling.Wasm.Tests.Core30;

internal static class SpecValues
{
    public static Value ReadValue(JsonElement item) => Decode(item, allowPatterns: false);

    // The harness integrity check exercises every expected pattern with a legal
    // witness. Runtime results always come from the connected interpreter.
    internal static Value ExampleResult(JsonElement item) => Decode(item, allowPatterns: true);

    private static Value Decode(JsonElement item, bool allowPatterns)
    {
        string type = item.String("type");
        if (allowPatterns && type == "either")
        {
            return ExampleResult(item.GetProperty("values")[0]);
        }

        if (allowPatterns && !item.TryGetProperty("value", out _))
        {
            return type switch
            {
                "refnull" or "nullexternref" => Value.ExternRef(null),
                "nullfuncref" => Value.FuncRef(null),
                "nullref" => Value.AnyRef(null),
                "nullexnref" => Value.ExnRef(null),
                "funcref" => Value.FuncRef(0),
                "externref" => Value.ExternRef(0),
                "structref" => Value.StructRef(0),
                "arrayref" or "eqref" => Value.ArrayRef(0),
                "i31ref" => Value.I31Ref(0),
                _ => throw new InvalidDataException($"Unknown pattern {type}")
            };
        }

        var raw = item.GetProperty("value");
        if (type == "v128")
        {
            var lane = item.String("lane_type");
            int width = LaneWidth(lane);
            CheckLength(raw, width);
            UInt128 bits = 0;
            int shift = 0;
            foreach (var field in raw.EnumerateArray())
            {
                bits |= (UInt128)ReadBits(field.GetString()!, lane, allowPatterns) << shift;
                shift += width;
            }
            return Value.V128(unchecked((ulong)bits), (ulong)(bits >> 64));
        }

        string text = raw.GetString()!;
        if (type is "externref" or "funcref" or "anyref" or "exnref")
        {
            ulong? id = text == "null" ? null : ulong.Parse(text, CultureInfo.InvariantCulture);
            return type switch
            {
                "externref" => Value.ExternRef(id),
                "funcref" => Value.FuncRef(id),
                "anyref" => Value.AnyRef(id),
                _ => Value.ExnRef(id)
            };
        }
        var code = type switch
        {
            "i32" => ValueTypeCode.I32,
            "i64" => ValueTypeCode.I64,
            "f32" => ValueTypeCode.F32,
            "f64" => ValueTypeCode.F64,
            _ => throw new InvalidDataException($"Unsupported value type {type}")
        };
        return new Value(code, ReadBits(text, type, allowPatterns));
    }

    private static int LaneWidth(string lane) => lane switch
    {
        "i8" => 8,
        "i16" => 16,
        "i32" or "f32" => 32,
        "i64" or "f64" => 64,
        _ => throw new InvalidDataException($"Unknown lane type {lane}")
    };

    private static void CheckLength(JsonElement lanes, int width)
    {
        if (lanes.GetArrayLength() != 128 / width)
        {
            throw new InvalidDataException($"Expected {128 / width} lanes of {width} bits");
        }
    }

    private static ulong ReadBits(string text, string type, bool allowPatterns)
    {
        if (allowPatterns && text is "nan:canonical" or "nan:arithmetic")
        {
            return CanonicalNaN(type);
        }

        int width = LaneWidth(type);
        if (text.StartsWith('-'))
        {
            long signed = long.Parse(text, CultureInfo.InvariantCulture);
            if (width < 64 && signed < -(1L << (width - 1)))
            {
                throw new InvalidDataException($"Operand {text} exceeds {type} width");
            }

            return unchecked((ulong)signed) & (ulong.MaxValue >> (64 - width));
        }
        var bits = ulong.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        if (width < 64 && bits >= (1UL << width))
        {
            throw new InvalidDataException($"Operand {text} exceeds {type} width");
        }

        return bits;
    }

    private static ulong CanonicalNaN(string type) => type switch
    {
        "f32" => 0x7FC0_0000UL,
        "f64" => 0x7FF8_0000_0000_0000UL,
        _ => throw new InvalidDataException($"NaN pattern on {type}")
    };

    private static bool MatchesNaN(string type, string pattern, ulong bits)
    {
        ulong magnitude = bits & (type == "f32" ? 0x7FFF_FFFFUL : 0x7FFF_FFFF_FFFF_FFFFUL);
        ulong canonical = CanonicalNaN(type);
        return pattern switch
        {
            "nan:canonical" => magnitude == canonical,
            "nan:arithmetic" => magnitude >= canonical,
            _ => throw new InvalidDataException($"Unknown NaN class {pattern}")
        };
    }

    public static void CheckResult(JsonElement expected, params Value[] actual)
    {
        if (expected.GetArrayLength() != actual.Length)
        {
            throw new InvalidDataException($"Expected {expected.GetArrayLength()} results, got {actual.Length}");
        }

        for (int i = 0; i < actual.Length; i++)
        {
            var item = expected[i];
            var value = actual[i];
            string type = item.String("type");
            if (type == "either")
            {
                if (value.Type == ValueTypeCode.V128 && !value.IsNull &&
                    item.GetProperty("values").EnumerateArray().Any(v => VectorError(v, value, i) is null))
                {
                    continue;
                }

                throw new InvalidDataException($"Result {i} expected one of {item}, got {value}");
            }
            if (!item.TryGetProperty("value", out _))
            {
                if (MatchesReference(type, value))
                {
                    continue;
                }

                throw new InvalidDataException($"Result {i} expected {item}, got {value}");
            }
            if (type == "v128" && value.Type == ValueTypeCode.V128 && !value.IsNull)
            {
                if (VectorError(item, value, i) is string error)
                {
                    throw new InvalidDataException(error);
                }

                continue;
            }
            if (item.String("type") is "f32" or "f64")
            {
                var pattern = item.String("value");
                if (pattern is "nan:canonical" or "nan:arithmetic")
                {
                    bool single = item.String("type") == "f32";
                    var code = single ? ValueTypeCode.F32 : ValueTypeCode.F64;
                    if (value.Type == code && !value.IsNull && value.HighBits == 0 &&
                        (!single || value.Bits <= uint.MaxValue) &&
                        MatchesNaN(item.String("type"), pattern, value.Bits))
                    {
                        continue;
                    }

                    throw new InvalidDataException($"Result {i} expected {item}, got {value}");
                }
            }
            if (item.String("type") == "v128" || ReadValue(item) != value)
            {
                throw new InvalidDataException($"Result {i} expected {item}, got {value}");
            }
        }
    }

    private static bool MatchesReference(string type, Value v)
    {
        if (v.Type < ValueTypeCode.FuncRef || v.HighBits != 0)
        {
            return false;
        }

        if (v.IsNull)
        {
            return type switch
            {
                "refnull" => true,
                "nullref" => v.Type == ValueTypeCode.AnyRef,
                "nullfuncref" => v.Type == ValueTypeCode.FuncRef,
                "nullexternref" => v.Type == ValueTypeCode.ExternRef,
                "nullexnref" => v.Type == ValueTypeCode.ExnRef,
                _ => false
            };
        }

        return type switch
        {
            "eqref" => v.Type is ValueTypeCode.I31Ref or ValueTypeCode.StructRef or ValueTypeCode.ArrayRef,
            "structref" => v.Type == ValueTypeCode.StructRef,
            "arrayref" => v.Type == ValueTypeCode.ArrayRef,
            "i31ref" => v.Type == ValueTypeCode.I31Ref,
            "funcref" => v.Type == ValueTypeCode.FuncRef,
            "externref" => v.Type == ValueTypeCode.ExternRef,
            _ => false
        };
    }

    private static string? VectorError(JsonElement item, Value value, int resultIndex)
    {
        string lane = item.String("lane_type");
        int width = LaneWidth(lane);
        var expected = item.GetProperty("value");
        CheckLength(expected, width);
        UInt128 bits = ((UInt128)value.HighBits << 64) | value.Bits;
        UInt128 mask = ((UInt128)1 << width) - 1;
        int i = 0;
        foreach (var field in expected.EnumerateArray())
        {
            ulong actual = (ulong)(bits & mask);
            string text = field.GetString()!;
            bool match = text is "nan:canonical" or "nan:arithmetic"
                ? MatchesNaN(lane, text, actual)
                : ReadBits(text, lane, allowPatterns: false) == actual;
            if (!match)
            {
                return $"Result {resultIndex}, {lane} lane {i} expected {text}, got 0x{actual:X}";
            }

            bits >>= width;
            i++;
        }
        return null;
    }
}
