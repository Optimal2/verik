// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Benchmarks;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (!ThreadPool.SetMaxThreads(4, 4))
        {
            Console.Error.WriteLine("Could not limit the thread pool to four threads. Set DOTNET_PROCESSOR_COUNT=4 and rerun scripts/benchmark.ps1.");
            return 2;
        }

        return await BenchmarkApplication.RunAsync(args, Console.Out).ConfigureAwait(false);
    }
}
