// SPDX-License-Identifier: Apache-2.0
using System.Text.Json;

namespace Starling.Wasm.Tests.Core20;

internal sealed class ScriptRunner(IWasmStore store, string script)
{
    private readonly Dictionary<string, IWasmInstance> named = new(StringComparer.Ordinal);
    private IWasmInstance? current;

    public static RunTotals Run(string script, IWasmStore store)
    {
        using var document = Fixtures.Open(script);
        var runner = new ScriptRunner(store, script);
        if (UsesSpectest(script, document))
        {
            store.Register("spectest", store.Instantiate(Fixtures.Spectest));
        }

        int assertions = 0, textCases = 0, commands = 0;
        foreach (var command in document.RootElement.GetProperty("commands").EnumerateArray())
        {
            if (Fixtures.IsText(command))
            {
                textCases++;
                continue;
            }
            string type = command.String("type");
            try
            {
                runner.Execute(command);
                commands++;
                if (type.StartsWith("assert_", StringComparison.Ordinal))
                {
                    assertions++;
                }
            }
            catch (Exception error)
            {
                string location = $"{script}:{command.GetProperty("line").GetInt32()}";
                string subject = command.TryGetProperty("action", out var action)
                    ? action.String("field") : command.Optional("filename") ?? "";
                throw new InvalidDataException($"{location} {type} {subject} — {error.Message}", error);
            }
        }
        return new RunTotals(commands, assertions, textCases);
    }

    // Hex escapes in a binary module name do not appear as the word spectest.
    private static bool UsesSpectest(string script, JsonDocument document)
    {
        if (Fixtures.Read("original/" + script).Span.IndexOf("spectest"u8) >= 0)
        {
            return true;
        }

        foreach (var command in document.RootElement.GetProperty("commands").EnumerateArray())
        {
            if (command.Optional("filename") is not string file)
            {
                continue;
            }

            string directory = script[..(script.LastIndexOf('/') + 1)];
            if (Fixtures.Read(directory + file).Span.IndexOf("spectest"u8) >= 0)
            {
                return true;
            }
        }
        return false;
    }

    internal void Execute(JsonElement command)
    {
        ReadOnlyMemory<byte> Binary() => Fixtures.ReadModule(script, command.String("filename"));
        Value[] Act() => RunAction(command.GetProperty("action"));
        string type = command.String("type");
        switch (type)
        {
            case "module":
                current = store.Instantiate(Binary());
                if (command.Optional("name") is string id)
                {
                    named[id] = current;
                }

                break;
            case "register":
                store.Register(command.String("as"), Resolve(command.Optional("name")));
                break;
            case "action":
                Act();
                break;
            case "assert_return":
                SpecValues.CheckResult(command.GetProperty("expected"), Act());
                break;
            case "assert_malformed":
            case "assert_invalid":
            case "assert_unlinkable":
            case "assert_uninstantiable":
                var bytes = Binary();
                CheckFailure(command, () => store.Instantiate(bytes));
                break;
            case "assert_exhaustion":
            case "assert_trap":
                CheckFailure(command, () => Act());
                break;
            default:
                throw new InvalidDataException($"Unknown command {type}");
        }
    }

    private IWasmInstance Resolve(string? id) => id is null
        ? current ?? throw new InvalidDataException("No current instance")
        : named[id];

    private Value[] RunAction(JsonElement action)
    {
        var instance = Resolve(action.Optional("module"));
        var export = action.String("field");
        return action.String("type") switch
        {
            "get" => [instance.GetGlobal(export)],
            "invoke" => instance.Invoke(export,
                action.GetProperty("args").EnumerateArray().Select(SpecValues.ReadValue).ToArray()),
            _ => throw new InvalidDataException("Unknown action")
        };
    }

    internal static void CheckFailure(JsonElement command, Action operation)
    {
        var kind = command.String("type") switch
        {
            "assert_malformed" => FailureKind.Malformed,
            "assert_invalid" => FailureKind.Invalid,
            "assert_unlinkable" => FailureKind.Unlinkable,
            "assert_uninstantiable" => FailureKind.InstantiationTrap,
            "assert_trap" => FailureKind.Trap,
            "assert_exhaustion" => FailureKind.Exhaustion,
            _ => throw new InvalidDataException("Unknown negative assertion")
        };
        Trap? expected = kind is FailureKind.Trap or FailureKind.InstantiationTrap
            ? ReadTrap(command.String("text")) : null;
        try
        {
            operation();
        }
        catch (WasmFailure failure)
        {
            if (failure.Kind == kind && failure.Reason == expected)
            {
                return;
            }

            throw new InvalidDataException(
                $"Expected {kind} {expected}, got {failure.Kind} {failure.Reason}", failure);
        }
        throw new InvalidDataException($"Expected {kind} {expected}, operation succeeded");
    }

    internal static Trap ReadTrap(string message) => message switch
    {
        "unreachable" => Trap.Unreachable,
        "out of bounds memory access" => Trap.MemoryBounds,
        "integer divide by zero" => Trap.DivideByZero,
        "integer overflow" => Trap.IntegerOverflow,
        "invalid conversion to integer" => Trap.InvalidConversion,
        "out of bounds table access" or "undefined element" => Trap.TableBounds,
        "uninitialized element" or "uninitialized element 2" => Trap.UninitializedElement,
        "indirect call type mismatch" => Trap.IndirectCallTypeMismatch,
        _ => throw new InvalidDataException($"Unknown trap description {message}")
    };
}

internal readonly record struct RunTotals(int Commands, int Assertions, int TextCases);

internal static class JsonFields
{
    public static string String(this JsonElement item, string key) =>
        item.GetProperty(key).GetString() ?? throw new InvalidDataException($"Missing {key}");
    public static string? Optional(this JsonElement item, string key) =>
        item.TryGetProperty(key, out var field) ? field.GetString() : null;
}
