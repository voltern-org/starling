// SPDX-License-Identifier: Apache-2.0
namespace Starling.Wasm.Tests.Core10;

[TestClass]
[TestCategory("Core10")]
public sealed class Core10Tests
{
    public required TestContext TestContext { get; set; }

    public static IEnumerable<object[]> Scripts()
    {
        foreach (string script in Fixtures.Scripts)
        {
            using var doc = Fixtures.Open(script);
            if (doc.RootElement.GetProperty("commands").EnumerateArray().Any(c => !Fixtures.IsText(c)))
            {
                yield return [script];
            }
        }
    }

    // One store per script. Assertions within a script can mutate shared state.
    [TestMethod]
    [DynamicData(nameof(Scripts))]
    public void RunScript(string script)
    {
        using var store = RuntimeAdapter.CreateStore();
        var result = ScriptRunner.Run(script, store);
        Assert.IsTrue(result.Commands > 0);
        TestContext.WriteLine($"{script} — {result.Commands} commands, {result.Assertions} assertions, " +
                         $"{result.TextCases} text assertions excluded");
    }
}
