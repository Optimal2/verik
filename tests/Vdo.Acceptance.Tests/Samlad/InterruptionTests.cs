// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Reflection;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.PostgreSql;
using Vdo.Service.Tests;

namespace Vdo.Acceptance.Tests.Samlad;

public sealed class InterruptionTests
{
    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "P11-INTERRUPT")]
    public async Task P11InterruptTransferBeforeAndAfterCommitHasAtMostOneFinalEvent()
    {
        await SamladPostgreSql.RunAsync(async (_, database) =>
        {
            var network = Guid.NewGuid().ToString("D");
            await using var service = await SamladServiceHarness.StartAsync(
                "postgresql", database.ApplicationConnectionString, network);
            var beforeIssue = await SamladServiceFlow.IssueOnlyAsync(service, "p11-interrupt-before");
            var beforeHead = await service.HeadAsync(beforeIssue.Object.ObjectId);
            var beforeTransfer = service.Transfer(
                beforeIssue.Object, beforeHead, service.OwnerA, service.OwnerB, "p11-interrupt-before-transfer");
            await AssertBeforeCommitInterruptionAsync(
                database.ApplicationConnectionString, network, service.RegisterKey, beforeTransfer);

            var afterIssue = await SamladServiceFlow.IssueOnlyAsync(service, "p11-interrupt-after");
            var afterHead = await service.HeadAsync(afterIssue.Object.ObjectId);
            var afterTransfer = service.Transfer(
                afterIssue.Object, afterHead, service.OwnerA, service.OwnerB, "p11-interrupt-after-transfer");
            await AssertAfterCommitInterruptionAsync(
                database.ApplicationConnectionString, network, service.RegisterKey, afterTransfer);
        });
    }

    private static async Task AssertBeforeCommitInterruptionAsync(
        string connectionString,
        string network,
        SyntheticKey key,
        TransferCommand transfer)
    {
        var (register, proxy) = CreateHookedRegister(connectionString, network, key);
        proxy.InterruptionPoint = "BeforeCommitAsync";
        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Transfer(transfer));
        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, error.ErrorCode);
        Assert.Equal(1, proxy.Interruptions);
        _ = Assert.Single((await register.GetHistory(transfer.Event.ObjectId, -1, 10)).Events);

        proxy.InterruptionPoint = null;
        var repeated = await register.Transfer(transfer);
        Assert.Equal(FinalityStatus.Final, repeated.Status);
        Assert.Equal(transfer.Event.EventHash, repeated.EventHash);
        Assert.Equal(2, (await register.GetHistory(transfer.Event.ObjectId, -1, 10)).Events.Count);
    }

    private static async Task AssertAfterCommitInterruptionAsync(
        string connectionString,
        string network,
        SyntheticKey key,
        TransferCommand transfer)
    {
        var (register, proxy) = CreateHookedRegister(connectionString, network, key);
        proxy.InterruptionPoint = "AfterCommitAsync";
        var committed = await register.Transfer(transfer);
        Assert.Equal(FinalityStatus.Final, committed.Status);
        Assert.Equal(transfer.Event.EventHash, committed.EventHash);
        Assert.Equal(1, proxy.Interruptions);

        proxy.InterruptionPoint = null;
        var repeated = await register.Transfer(transfer);
        Assert.Equal(committed.EventHash, repeated.EventHash);
        Assert.Equal(committed.Sequence, repeated.Sequence);
        Assert.Equal(committed.Receipt.ReceiptHash, repeated.Receipt.ReceiptHash);
        Assert.Equal(2, (await register.GetHistory(transfer.Event.ObjectId, -1, 10)).Events.Count);
    }

    private static (PostgreSqlRegister Register, InterruptWriteHookProxy Hook) CreateHookedRegister(
        string connectionString,
        string network,
        SyntheticKey key)
    {
        var hookType = typeof(PostgreSqlRegister).Assembly.GetType(
            "Vdo.Register.PostgreSql.IPostgreSqlWriteHook", throwOnError: true)!;
        var proxy = (InterruptWriteHookProxy)DispatchProxy.Create(hookType, typeof(InterruptWriteHookProxy));
        var constructor = typeof(PostgreSqlRegister).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [
                typeof(string), typeof(string), typeof(ISignatureVerifier), typeof(IReceiptSigner),
                typeof(PostgreSqlRegisterOptions), typeof(TimeProvider), hookType, typeof(RegisterReference),
            ],
            modifiers: null) ?? throw new InvalidOperationException("The documented PostgreSQL write-hook constructor is unavailable.");
        var signatures = new SamladSignatureProvider(key);
        var register = (PostgreSqlRegister)constructor.Invoke([
            connectionString,
            network,
            signatures,
            signatures,
            new PostgreSqlRegisterOptions { RetryBaseDelay = TimeSpan.FromMilliseconds(1) },
            new SamladFixedTimeProvider(),
            proxy,
            null,
        ]);
        return (register, proxy);
    }
}

public class InterruptWriteHookProxy : DispatchProxy
{
    public string? InterruptionPoint { get; set; }

    public int Interruptions { get; private set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is not null && targetMethod.Name == InterruptionPoint)
        {
            Interruptions++;
            throw new TimeoutException($"Synthetic process interruption at {InterruptionPoint}.");
        }

        return Task.CompletedTask;
    }
}
