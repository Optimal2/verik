// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("Vdo.Register.PostgreSql.Tests.PostgreSqlTestFramework", "Vdo.Register.PostgreSql.Tests")]

namespace Vdo.Register.PostgreSql.Tests;

public sealed class PostgreSqlTestFramework(IMessageSink diagnosticMessageSink) : XunitTestFramework(diagnosticMessageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new PostgreSqlTestFrameworkExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);
}

public sealed class PostgreSqlTestFrameworkExecutor(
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
        using var runner = new PostgreSqlTestAssemblyRunner(
            TestAssembly, testCases, DiagnosticMessageSink, executionMessageSink, executionOptions);
        await runner.RunAsync();
    }
}

public sealed class PostgreSqlTestAssemblyRunner(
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
        if (PostgreSqlAvailability.IsAvailable)
        {
            return base.RunTestCollectionAsync(messageBus, testCollection, testCases, cancellationTokenSource);
        }

        return base.RunTestCollectionAsync(
            messageBus,
            testCollection,
            // Tests marked UtanPostgres=true need no database. They keep the assembly from reporting zero
            // executed tests on a machine without PostgreSQL binaries; every other test is reported as skipped.
            testCases.Select(testCase => RunsWithoutPostgreSql(testCase) ? testCase : new DynamicallySkippedTestCase(testCase)),
            cancellationTokenSource);
    }

    private static bool RunsWithoutPostgreSql(IXunitTestCase testCase) =>
        testCase.Traits.TryGetValue("UtanPostgres", out var values) &&
        values.Contains("true", StringComparer.OrdinalIgnoreCase);
}

public sealed class DynamicallySkippedTestCase : LongLivedMarshalByRefObject, IXunitTestCase
{
    private IXunitTestCase _inner;

    public DynamicallySkippedTestCase()
    {
        _inner = null!;
    }

    public DynamicallySkippedTestCase(IXunitTestCase inner)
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
        CancellationTokenSource cancellationTokenSource)
    {
        return new XunitTestCaseRunner(
            this,
            DisplayName,
            PostgreSqlAvailability.UnavailableReason,
            constructorArguments,
            TestMethodArguments,
            messageBus,
            aggregator,
            cancellationTokenSource).RunAsync();
    }
}
