// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Xunit.Abstractions;
using Xunit.Sdk;

namespace Vdo.Register.ScooterCoin.Node.Tests;

[AttributeUsage(AttributeTargets.Method)]
[XunitTestCaseDiscoverer("Vdo.Register.ScooterCoin.Node.Tests.RegtestFactDiscoverer", "Vdo.Register.ScooterCoin.Node.Tests")]
public sealed class RegtestFactAttribute : FactAttribute
{
}

public sealed class RegtestFactDiscoverer : IXunitTestCaseDiscoverer
{
    private readonly IMessageSink _diagnosticMessageSink;

    public RegtestFactDiscoverer(IMessageSink diagnosticMessageSink)
    {
        _diagnosticMessageSink = diagnosticMessageSink;
    }

    public IEnumerable<IXunitTestCase> Discover(
        ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod,
        IAttributeInfo factAttribute)
    {
        yield return new RegtestTestCase(
            _diagnosticMessageSink,
            discoveryOptions.MethodDisplayOrDefault(),
            discoveryOptions.MethodDisplayOptionsOrDefault(),
            testMethod);
    }
}

public sealed class RegtestTestCase : XunitTestCase
{
    [Obsolete("Called by the xUnit deserializer.", true)]
    public RegtestTestCase()
    {
    }

    public RegtestTestCase(
        IMessageSink diagnosticMessageSink,
        TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions,
        ITestMethod testMethod)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod)
    {
    }

    public override async Task<RunSummary> RunAsync(
        IMessageSink diagnosticMessageSink,
        IMessageBus messageBus,
        object[] constructorArguments,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VERIK_REGTEST_RPC_URL")))
        {
            SkipReason = "KraverRegtestRpc: VERIK_REGTEST_RPC_URL is not set.";
        }

        return await base.RunAsync(diagnosticMessageSink, messageBus, constructorArguments, aggregator, cancellationTokenSource);
    }
}
