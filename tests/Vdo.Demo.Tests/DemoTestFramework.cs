// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Reflection;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("Vdo.Demo.Tests.DemoTestFramework", "Vdo.Demo.Tests")]

namespace Vdo.Demo.Tests;

public sealed class DemoTestFramework(IMessageSink diagnosticMessageSink) : XunitTestFramework(diagnosticMessageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new DemoTestFrameworkExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);
}

public sealed class DemoTestFrameworkExecutor(
    AssemblyName assemblyName,
    ISourceInformationProvider sourceInformationProvider,
    IMessageSink diagnosticMessageSink)
    : XunitTestFrameworkExecutor(assemblyName, sourceInformationProvider, diagnosticMessageSink)
{
    protected override async void RunTestCases(
        IEnumerable<IXunitTestCase> testCases,
        IMessageSink executionMessageSink,
        ITestFrameworkExecutionOptions executionOptions)
    {
        using var runner = new DemoTestAssemblyRunner(
            TestAssembly, testCases, DiagnosticMessageSink, executionMessageSink, executionOptions);
        await runner.RunAsync();
    }
}

public sealed class DemoTestAssemblyRunner(
    ITestAssembly testAssembly,
    IEnumerable<IXunitTestCase> testCases,
    IMessageSink diagnosticMessageSink,
    IMessageSink executionMessageSink,
    ITestFrameworkExecutionOptions executionOptions)
    : XunitTestAssemblyRunner(testAssembly, testCases, diagnosticMessageSink, executionMessageSink, executionOptions)
{
    protected override Task<RunSummary> RunTestCollectionAsync(
        IMessageBus messageBus,
        ITestCollection testCollection,
        IEnumerable<IXunitTestCase> testCases,
        CancellationTokenSource cancellationTokenSource)
    {
        var selected = testCases.Select(testCase =>
            !DemoPostgreSqlAvailability.IsAvailable && testCase.Traits.ContainsKey("KraverPostgres")
                ? new DynamicallySkippedPostgresTestCase(testCase)
                : testCase);
        return base.RunTestCollectionAsync(messageBus, testCollection, selected, cancellationTokenSource);
    }
}

public sealed class DynamicallySkippedPostgresTestCase : LongLivedMarshalByRefObject, IXunitTestCase
{
    private IXunitTestCase _inner;

    public DynamicallySkippedPostgresTestCase()
    {
        _inner = null!;
    }

    public DynamicallySkippedPostgresTestCase(IXunitTestCase inner)
    {
        _inner = inner;
    }

    public string DisplayName => _inner.DisplayName;
    public Exception? InitializationException => _inner.InitializationException;
    public IMethodInfo Method => _inner.Method;
    public string? SkipReason => _inner.SkipReason;
    public ISourceInformation? SourceInformation { get => _inner.SourceInformation; set => _inner.SourceInformation = value; }
    public ITestMethod TestMethod => _inner.TestMethod;
    public object[]? TestMethodArguments => _inner.TestMethodArguments;
    public int Timeout => _inner.Timeout;
    public Dictionary<string, List<string>> Traits => _inner.Traits;
    public string UniqueID => _inner.UniqueID;

    public void Deserialize(IXunitSerializationInfo info) => ((IXunitSerializable)_inner).Deserialize(info);

    public void Serialize(IXunitSerializationInfo info) => ((IXunitSerializable)_inner).Serialize(info);

    public Task<RunSummary> RunAsync(
        IMessageSink diagnosticMessageSink,
        IMessageBus messageBus,
        object[] constructorArguments,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource) =>
        new XunitTestCaseRunner(
            this,
            DisplayName,
            DemoPostgreSqlAvailability.UnavailableReason,
            constructorArguments,
            TestMethodArguments,
            messageBus,
            aggregator,
            cancellationTokenSource).RunAsync();
}
