// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Reflection;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Xunit.Sdk;

namespace Vdo.Register.Conformance;

public abstract class RegisterConformanceTests
{
    protected RegisterConformanceTests(IRegisterAdapterFactory adapterFactory)
    {
        ArgumentNullException.ThrowIfNull(adapterFactory);
        AdapterFactory = adapterFactory;
        Signatures = new SyntheticSignatureProvider();
    }

    protected IRegisterAdapterFactory AdapterFactory { get; }

    protected SyntheticSignatureProvider Signatures { get; }

    [Fact]
    public async Task Issue_commits_final_object_head_history_and_receipt()
    {
        var register = CreateRegister();
        var command = Fixture().Issue("issue-final");
        var result = await RequireFinal(register, await register.Issue(command));

        Assert.Equal(0, result.Sequence);
        Assert.Equal(command.Event.EventHash, result.EventHash);
        var stored = await register.GetObject(command.Object.ObjectId);
        Assert.Equal(VdoJson.SerializeObject(command.Object), VdoJson.SerializeObject(stored.Object));
        Assert.Equal(command.Event.ObjectHash, stored.ObjectHash);
        var head = await register.GetHead(command.Object.ObjectId);
        Assert.Equal(0, head.Sequence);
        Assert.Equal(command.Event.EventHash, head.EventHash);
        Assert.Equal(ObjectState.Active, head.State);
        Assert.Equal(command.Object.Owner, head.Owner);
        Assert.Equal(FinalityStatus.Final, head.ReceiptStatus);
        var history = await register.GetHistory(command.Object.ObjectId, -1, 10);
        Assert.Single(history.Events);
        Assert.Null(history.NextAfterSequence);
        var receipt = await register.GetReceipt(command.Object.ObjectId, command.Event.EventHash);
        Assert.Equal(result.Receipt, receipt);
        Assert.Equal("authoritative", receipt.Role);
        Assert.Equal(command.Object.Register.Track, receipt.Track);
        Assert.Equal(command.Object.Register.Network, receipt.Network);
    }

    [Fact]
    public async Task Issue_exact_idempotent_retry_returns_original_without_duplicate()
    {
        var register = CreateRegister();
        var command = Fixture().Issue("issue-repeat");
        var first = await RequireFinal(register, await register.Issue(command));
        var second = await register.Issue(command);

        Assert.Equal(first, second);
        Assert.Single((await register.GetHistory(command.Object.ObjectId, -1, 10)).Events);
        Assert.Single((await register.Replay(null, 10)).Entries);
    }

    [Fact]
    public async Task Issue_reused_key_with_other_request_returns_idempotency_conflict()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var first = fixture.Issue("issue-conflict");
        _ = await RequireFinal(register, await register.Issue(first));
        var other = fixture.Issue("issue-conflict");

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Issue(other));
        Assert.Equal(RegisterErrorCodes.IdempotencyConflict, error.ErrorCode);
        Assert.Single((await register.Replay(null, 10)).Entries);
    }

    [Fact]
    public async Task Issue_duplicate_object_with_new_key_returns_already_exists()
    {
        var register = CreateRegister();
        var command = Fixture().Issue("issue-original");
        _ = await RequireFinal(register, await register.Issue(command));

        var error = await Assert.ThrowsAsync<RegisterException>(() =>
            register.Issue(command with { IdempotencyKey = "issue-new-key" }));
        Assert.Equal(RegisterErrorCodes.AlreadyExists, error.ErrorCode);
        Assert.Single((await register.Replay(null, 10)).Entries);
    }

    [Fact]
    public async Task Issue_invalid_signature_returns_invalid_signature_without_append()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var command = fixture.Issue("issue-bad-signature");
        command = command with { Event = SyntheticRegisterFixture.WithInvalidActorSignature(command.Event) };

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Issue(command));
        Assert.Equal(RegisterErrorCodes.InvalidSignature, error.ErrorCode);
        var missing = await Assert.ThrowsAsync<RegisterException>(() => register.GetObject(command.Object.ObjectId));
        Assert.Equal(RegisterErrorCodes.NotFound, missing.ErrorCode);
        Assert.Empty((await register.Replay(null, 10)).Entries);
    }

    [Fact]
    public async Task Issue_invalid_object_signature_returns_invalid_signature_without_append()
    {
        var register = CreateRegister();
        var command = Fixture().Issue("issue-bad-object-signature");
        var issuer = command.Object.Issuer;
        command = command with
        {
            Object = command.Object with
            {
                IssuerSignature = new Signature(issuer.Suite, issuer.KeyId, Base64Url.Encode(new byte[64])),
            },
        };

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Issue(command));

        Assert.Equal(RegisterErrorCodes.InvalidSignature, error.ErrorCode);
        Assert.Empty((await register.Replay(null, 10)).Entries);
    }

    [Fact]
    public async Task Issue_wrong_register_binding_returns_policy_denied()
    {
        var register = CreateRegister();
        var otherNetwork = AdapterFactory.Register.Track == "postgresql"
            ? Guid.NewGuid().ToString("D")
            : "another-synthetic-network";
        var otherRegister = AdapterFactory.Register with { Network = otherNetwork };
        var command = Fixture().Issue("issue-policy", otherRegister);

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Issue(command));
        Assert.Equal(RegisterErrorCodes.PolicyDenied, error.ErrorCode);
        Assert.Empty((await register.Replay(null, 10)).Entries);
    }

    [Fact]
    public async Task Transfer_moves_head_owner_and_returns_matching_receipt()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("transfer-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var oldHead = await register.GetHead(issue.Object.ObjectId);
        var recipient = SyntheticSignatureProvider.CreateKey("synthetic-owner-b");
        var transfer = SyntheticRegisterFixture.Transfer(issue.Object, oldHead, recipient, "transfer-final");
        var result = await RequireFinal(register, await register.Transfer(transfer));

        Assert.Equal(1, result.Sequence);
        var head = await register.GetHead(issue.Object.ObjectId);
        Assert.Equal(1, head.Sequence);
        Assert.Equal(transfer.Event.EventHash, head.EventHash);
        Assert.Equal(recipient, head.Owner);
        Assert.Equal(ObjectState.Active, head.State);
        var history = await register.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal(2, history.Events.Count);
        Assert.Equal(issue.Event.EventHash, history.Events[0].EventHash);
        Assert.Equal(transfer.Event.EventHash, history.Events[1].EventHash);
        Assert.Equal(result.Receipt, await register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash));
        var oldReceipt = await register.GetReceipt(issue.Object.ObjectId, issue.Event.EventHash);
        Assert.Equal(issue.Event.EventHash, oldReceipt.EventHash);
        Assert.Equal(0, oldReceipt.Sequence);
    }

    [Fact]
    public async Task Transfer_exact_idempotent_retry_returns_original_without_duplicate()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("transfer-repeat-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var head = await register.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "transfer-repeat");
        var first = await RequireFinal(register, await register.Transfer(transfer));
        var second = await register.Transfer(transfer);

        Assert.Equal(first, second);
        Assert.Equal(2, (await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
        Assert.Equal(2, (await register.Replay(null, 10)).Entries.Count);
    }

    [Fact]
    public async Task Transfer_reused_key_with_other_request_returns_idempotency_conflict()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("transfer-conflict-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var head = await register.GetHead(issue.Object.ObjectId);
        var first = SyntheticRegisterFixture.Transfer(issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "transfer-key-conflict");
        _ = await RequireFinal(register, await register.Transfer(first));
        var other = SyntheticRegisterFixture.Transfer(issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-c"), "transfer-key-conflict");

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Transfer(other));
        Assert.Equal(RegisterErrorCodes.IdempotencyConflict, error.ErrorCode);
        Assert.Equal(2, (await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
    }

    [Fact]
    public async Task Transfer_from_losing_head_returns_conflicting_transfer_with_safe_current_head()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("transfer-loser-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var oldHead = await register.GetHead(issue.Object.ObjectId);
        var winner = SyntheticRegisterFixture.Transfer(issue.Object, oldHead, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "transfer-winner");
        var loser = SyntheticRegisterFixture.Transfer(issue.Object, oldHead, SyntheticSignatureProvider.CreateKey("synthetic-owner-c"), "transfer-loser");
        var winningResult = await RequireFinal(register, await register.Transfer(winner));

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Transfer(loser));
        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, error.ErrorCode);
        Assert.Equal(winningResult.EventHash, error.Details["actual_head_event_hash"]);
        Assert.Equal("1", error.Details["actual_head_sequence"]);
        Assert.Equal(oldHead.EventHash, error.Details["expected_previous_hash"]);
        Assert.DoesNotContain(error.Details, pair => pair.Key.Contains("sql", StringComparison.OrdinalIgnoreCase));
        var history = await register.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal(2, history.Events.Count);
        Assert.Equal(winningResult.EventHash, history.Events[^1].EventHash);
    }

    [Fact]
    public async Task Transfer_by_wrong_owner_returns_wrong_owner()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("wrong-owner-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var head = await register.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(
            issue.Object,
            head,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-b"),
            "wrong-owner-transfer",
            issue.Object.Issuer);

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Transfer(transfer));
        Assert.Equal(RegisterErrorCodes.WrongOwner, error.ErrorCode);
        Assert.Single((await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events);
    }

    [Fact]
    public async Task Transfer_with_invalid_sequence_returns_invalid_event_without_append()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("invalid-sequence-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var head = await register.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "invalid-sequence");
        transfer = transfer with { Event = SyntheticRegisterFixture.ResignEvent(transfer.Event with { Sequence = 7 }) };

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Transfer(transfer));
        Assert.Equal(RegisterErrorCodes.InvalidEvent, error.ErrorCode);
        Assert.Single((await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events);
    }

    [Fact]
    public async Task Transfer_with_broken_previous_hash_returns_invalid_event_without_append()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("invalid-previous-hash-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var head = await register.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(
            issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "invalid-previous-hash");
        transfer = transfer with
        {
            Event = SyntheticRegisterFixture.ResignEvent(transfer.Event with
            {
                PreviousHash = Base64Url.Encode(new byte[32]),
            }),
        };

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Transfer(transfer));

        Assert.Equal(RegisterErrorCodes.InvalidEvent, error.ErrorCode);
        Assert.Single((await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events);
    }

    [Fact]
    public async Task Revoke_is_terminal_and_exact_retry_remains_idempotent()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("revoke-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var oldHead = await register.GetHead(issue.Object.ObjectId);
        var revoke = SyntheticRegisterFixture.Revoke(issue.Object, oldHead, "revoke-final");
        var result = await RequireFinal(register, await register.Revoke(revoke));
        var repeated = await register.Revoke(revoke);

        Assert.Equal(result, repeated);
        var head = await register.GetHead(issue.Object.ObjectId);
        Assert.Equal(ObjectState.Revoked, head.State);
        Assert.Equal(oldHead.Owner, head.Owner);
        Assert.Equal(1, head.Sequence);
        var transfer = SyntheticRegisterFixture.Transfer(issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "after-revoke");
        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Transfer(transfer));
        Assert.Equal(RegisterErrorCodes.Revoked, error.ErrorCode);
        var anotherRevoke = SyntheticRegisterFixture.Revoke(issue.Object, head, "another-revoke");
        error = await Assert.ThrowsAsync<RegisterException>(() => register.Revoke(anotherRevoke));
        Assert.Equal(RegisterErrorCodes.Revoked, error.ErrorCode);
        Assert.Equal(2, (await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
    }

    [Fact]
    public async Task Revoke_reused_key_with_other_request_returns_idempotency_conflict()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("revoke-conflict-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var head = await register.GetHead(issue.Object.ObjectId);
        var revoke = SyntheticRegisterFixture.Revoke(issue.Object, head, "revoke-key-conflict");
        _ = await RequireFinal(register, await register.Revoke(revoke));
        var other = revoke with
        {
            Event = SyntheticRegisterFixture.ResignEvent(revoke.Event with
            {
                Reason = new EventReason("different_synthetic_reason", null),
            }),
        };

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Revoke(other));

        Assert.Equal(RegisterErrorCodes.IdempotencyConflict, error.ErrorCode);
        Assert.Equal(2, (await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
    }

    [Fact]
    public async Task Revoke_from_stale_head_returns_stale_head()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("revoke-stale-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var oldHead = await register.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(issue.Object, oldHead, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "revoke-stale-transfer");
        _ = await RequireFinal(register, await register.Transfer(transfer));
        var revoke = SyntheticRegisterFixture.Revoke(issue.Object, oldHead, "revoke-stale");

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Revoke(revoke));
        Assert.Equal(RegisterErrorCodes.StaleHead, error.ErrorCode);
        Assert.Equal(transfer.Event.EventHash, error.Details["actual_head_event_hash"]);
        Assert.Equal(2, (await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
    }

    [Fact]
    public async Task Revoke_by_non_issuer_returns_invalid_event()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("revoke-actor-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var head = await register.GetHead(issue.Object.ObjectId);
        var revoke = SyntheticRegisterFixture.Revoke(issue.Object, head, "revoke-wrong-actor", issue.Object.Owner);

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Revoke(revoke));
        Assert.Equal(RegisterErrorCodes.InvalidEvent, error.ErrorCode);
        Assert.Single((await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events);
    }

    [Fact]
    public async Task GetObject_unknown_returns_not_found()
    {
        var register = CreateRegister();
        var error = await Assert.ThrowsAsync<RegisterException>(() => register.GetObject(Guid.NewGuid()));
        Assert.Equal(RegisterErrorCodes.NotFound, error.ErrorCode);
    }

    [Fact]
    public async Task GetHistory_pages_exclusive_ranges_and_repeats_identical_bytes()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("history-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var head0 = await register.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(issue.Object, head0, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "history-transfer");
        _ = await RequireFinal(register, await register.Transfer(transfer));
        var head1 = await register.GetHead(issue.Object.ObjectId);
        var revoke = SyntheticRegisterFixture.Revoke(issue.Object, head1, "history-revoke");
        _ = await RequireFinal(register, await register.Revoke(revoke));

        var first = await register.GetHistory(issue.Object.ObjectId, -1, 1);
        var repeated = await register.GetHistory(issue.Object.ObjectId, -1, 1);
        Assert.Equal(0, first.NextAfterSequence);
        Assert.Equal(VdoJson.SerializeEvent(first.Events[0]), VdoJson.SerializeEvent(repeated.Events[0]));
        var second = await register.GetHistory(issue.Object.ObjectId, first.NextAfterSequence!.Value, 1);
        Assert.Equal(1, second.NextAfterSequence);
        var third = await register.GetHistory(issue.Object.ObjectId, second.NextAfterSequence!.Value, 1);
        Assert.Null(third.NextAfterSequence);
        Assert.Equal([0L, 1L, 2L], first.Events.Concat(second.Events).Concat(third.Events).Select(item => item.Sequence).ToArray());
        var empty = await register.GetHistory(issue.Object.ObjectId, 2, 10);
        Assert.Empty(empty.Events);
        Assert.Null(empty.NextAfterSequence);
    }

    [Fact]
    public async Task GetHistory_rejects_invalid_limits()
    {
        var register = CreateRegister();
        var issue = Fixture().Issue("history-limit-base");
        _ = await RequireFinal(register, await register.Issue(issue));

        var zero = await Assert.ThrowsAsync<RegisterException>(() => register.GetHistory(issue.Object.ObjectId, -1, 0));
        var negative = await Assert.ThrowsAsync<RegisterException>(() => register.GetHistory(issue.Object.ObjectId, -2, 1));
        Assert.Equal(RegisterErrorCodes.InvalidEvent, zero.ErrorCode);
        Assert.Equal(RegisterErrorCodes.InvalidEvent, negative.ErrorCode);
    }

    [Fact]
    public async Task GetReceipt_unknown_hash_returns_not_found()
    {
        var register = CreateRegister();
        var issue = Fixture().Issue("receipt-missing-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var unknownHash = Base64Url.Encode(new byte[32]);

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.GetReceipt(issue.Object.ObjectId, unknownHash));
        Assert.Equal(RegisterErrorCodes.NotFound, error.ErrorCode);
    }

    [Fact]
    public async Task Replay_has_stable_global_order_paging_and_no_duplicates()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issueA = fixture.Issue("replay-a");
        var issueB = fixture.Issue("replay-b");
        _ = await RequireFinal(register, await register.Issue(issueA));
        _ = await RequireFinal(register, await register.Issue(issueB));
        var headA = await register.GetHead(issueA.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(issueA.Object, headA, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "replay-transfer");
        _ = await RequireFinal(register, await register.Transfer(transfer));

        var first = await register.Replay(null, 2);
        var repeated = await register.Replay(null, 2);
        Assert.Equal(first.Entries.Select(item => item.Cursor), repeated.Entries.Select(item => item.Cursor));
        Assert.Equal(first.Entries.Select(item => item.Event.EventHash), repeated.Entries.Select(item => item.Event.EventHash));
        Assert.NotNull(first.NextCursor);
        var second = await register.Replay(first.NextCursor, 2);
        Assert.Null(second.NextCursor);
        Assert.Equal(
            [issueA.Event.EventHash, issueB.Event.EventHash, transfer.Event.EventHash],
            first.Entries.Concat(second.Entries).Select(item => item.Event.EventHash).ToArray());
        Assert.Equal(3, first.Entries.Concat(second.Entries).Select(item => item.Cursor).Distinct(StringComparer.Ordinal).Count());
        Assert.All(first.Entries.Concat(second.Entries), item =>
            Assert.Equal(item.Object.ObjectId, item.Event.ObjectId));
    }

    [Fact]
    public async Task Replay_rejects_invalid_cursor()
    {
        var register = CreateRegister();
        var issue = Fixture().Issue("replay-cursor-base");
        _ = await RequireFinal(register, await register.Issue(issue));

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Replay("not-a-cursor", 1));
        Assert.Equal(RegisterErrorCodes.InvalidEvent, error.ErrorCode);
    }

    [Fact]
    public async Task Concurrent_transfers_from_same_head_have_exactly_one_winner()
    {
        var register = CreateRegister();
        var fixture = Fixture();
        var issue = fixture.Issue("race-base");
        _ = await RequireFinal(register, await register.Issue(issue));
        var oldHead = await register.GetHead(issue.Object.ObjectId);
        var first = SyntheticRegisterFixture.Transfer(issue.Object, oldHead, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "race-b");
        var second = SyntheticRegisterFixture.Transfer(issue.Object, oldHead, SyntheticSignatureProvider.CreateKey("synthetic-owner-c"), "race-c");
        using var barrier = new Barrier(2);

        async Task<TransferOutcome> Run(TransferCommand command)
        {
            await Task.Yield();
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
            {
                throw new XunitException("The concurrency barrier timed out.");
            }

            try
            {
                return new TransferOutcome(await register.Transfer(command), null);
            }
            catch (RegisterException exception)
            {
                return new TransferOutcome(null, exception);
            }
        }

        var outcomes = await Task.WhenAll(Run(first), Run(second));
        Assert.Equal(1, outcomes.Count(item => item.Result is not null));
        var loser = Assert.Single(outcomes, item => item.Error is not null);
        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, loser.Error!.ErrorCode);
        var winner = await RequireFinal(register, outcomes.Single(item => item.Result is not null).Result!);
        var history = await register.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal(2, history.Events.Count);
        Assert.Equal([0L, 1L], history.Events.Select(item => item.Sequence).ToArray());
        Assert.Equal(2, history.Events.Select(item => item.EventHash).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(winner.EventHash, history.Events[^1].EventHash);
    }

    [Fact]
    public void Request_hash_covers_full_request_and_is_deterministic()
    {
        var fixture = Fixture();
        var issue = fixture.Issue("request-hash");
        var same = RegisterRequestHash.Compute(issue);
        Assert.Equal(same, RegisterRequestHash.Compute(issue));
        Assert.NotEqual(same, RegisterRequestHash.Compute(issue with { IdempotencyKey = "request-hash-other" }));
        Assert.Equal(32, Base64Url.DecodeHash(same).Length);
    }

    [Fact]
    public void Register_exception_has_safe_public_messages_and_details()
    {
        var error = new RegisterException(
            RegisterErrorCodes.ConflictingTransfer,
            new Dictionary<string, string> { ["actual_head_sequence"] = "1" });
        Assert.Equal("Another transfer won from the expected head.", error.Message);
        Assert.Equal("1", error.Details["actual_head_sequence"]);
        Assert.Throws<ArgumentException>(() => new RegisterException(
            RegisterErrorCodes.Internal,
            new Dictionary<string, string> { ["sql"] = "internal text" }));
        Assert.Throws<ArgumentException>(() => new RegisterException("unregistered_error"));
    }

    [Fact]
    public void Concrete_adapter_inherits_every_core_case_and_declares_adapter_trait()
    {
        var concreteType = GetType();
        Assert.False(concreteType.IsAbstract, "The adapter test class must be concrete.");
        var coreCases = typeof(RegisterConformanceTests)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(method => method.DeclaringType == typeof(RegisterConformanceTests) &&
                             method.GetCustomAttributes<FactAttribute>(inherit: false).Any())
            .ToArray();
        Assert.NotEmpty(coreCases);
        foreach (var coreCase in coreCases)
        {
            var inherited = concreteType.GetMethod(coreCase.Name, coreCase.GetParameters().Select(item => item.ParameterType).ToArray());
            Assert.True(
                inherited is not null && inherited.DeclaringType == typeof(RegisterConformanceTests),
                $"The adapter must inherit core case {coreCase.Name} without hiding or replacing it.");
        }

        var traits = concreteType.GetCustomAttributesData()
            .Where(attribute => attribute.AttributeType == typeof(TraitAttribute) &&
                                attribute.ConstructorArguments.Count == 2 &&
                                attribute.ConstructorArguments[0].Value as string == "Adapter")
            .ToArray();
        var trait = Assert.Single(traits);
        Assert.False(
            string.IsNullOrWhiteSpace(trait.ConstructorArguments[1].Value as string),
            "The Adapter trait must have a non-empty value.");
    }

    protected IRegister CreateRegister() => AdapterFactory.Create();

    private SyntheticRegisterFixture Fixture() => new(Signatures, AdapterFactory.Register);

    private static async Task<CommitResult> RequireFinal(IRegister register, CommitResult result)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (result.Status == FinalityStatus.Final)
            {
                Assert.Equal(FinalityStatus.Final, result.Receipt.Status);
                Assert.Equal(result.EventHash, result.Receipt.EventHash);
                Assert.Equal(result.Sequence, result.Receipt.Sequence);
                HashBindings.ValidateReceiptHash(result.Receipt);
                return result;
            }

            if (result.Status == FinalityStatus.Reorged)
            {
                throw new XunitException("The committed event was reorged before the conformance assertion.");
            }

            if (result.Status != FinalityStatus.Pending)
            {
                throw new XunitException("The commit result has an unknown finality status.");
            }

            var receipt = await register.GetReceipt(result.Receipt.ObjectId, result.EventHash);
            result = new CommitResult(receipt.Status, result.EventHash, result.Sequence, receipt);
            if (receipt.Status == FinalityStatus.Pending)
            {
                await Task.Delay(10);
            }
        }

        throw new XunitException("The register did not reach finality within the bounded polling interval.");
    }

    private sealed record TransferOutcome(CommitResult? Result, RegisterException? Error);
}
