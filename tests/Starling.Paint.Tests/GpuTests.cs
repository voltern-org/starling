// SPDX-License-Identifier: Apache-2.0
namespace Starling.Paint.Tests;

/// <summary>
/// GPU paint is frozen: the WebGPU path crashes the test host with the current
/// packages wherever an adapter exists. GPU tests run only when
/// <c>STARLING_GPU_TESTS=1</c> is set.
/// </summary>
internal static class GpuTests
{
    public static void SkipUnlessEnabled()
    {
        if (Environment.GetEnvironmentVariable("STARLING_GPU_TESTS") != "1")
        {
            Assert.Inconclusive("GPU paint is frozen. Set STARLING_GPU_TESTS=1 to run GPU tests.");
        }
    }
}
