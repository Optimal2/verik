// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Benchmarks;

public sealed record BenchmarkReport(
    string Format,
    DateTimeOffset StartedAtUtc,
    double DurationMilliseconds,
    string Profile,
    int MaxThreads,
    BenchmarkMachine Machine,
    IReadOnlyList<BenchmarkMeasurement> Measurements);

public sealed record BenchmarkMachine(
    string OperatingSystem,
    string Runtime,
    int VisibleLogicalProcessors);

public sealed record BenchmarkMeasurement(
    string Name,
    string Category,
    string Status,
    string WorkloadUnit,
    int WorkloadSize,
    int Iterations,
    int WarmupIterations,
    double ElapsedMilliseconds,
    double MeanMilliseconds,
    double ThroughputPerSecond,
    string? Details = null)
{
    public static BenchmarkMeasurement Skip(string name, string category, string unit, int workloadSize, string details) =>
        new(name, category, "skipped", unit, workloadSize, 0, 0, 0, 0, 0, details);
}
