// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;

namespace Vdo.Service.Tests;

public sealed class ServiceAdversarialTests
{
    private static readonly string[] Adapters = ["memory", "scootercoin", "fabric"];
    private static readonly string[] WriteOperations = ["issue", "transfer", "revoke"];
    private static readonly string[] ReadSuffixes = ["", "/head", "/history", "/proof"];
    private static readonly string[] IdempotencyKinds = ["missing", "empty", "whitespace", "leading_space", "trailing_space", "too_long", "duplicate"];
    private static readonly string[] DuplicateIdempotencyKeys = ["first-key", "second-key"];

    public static TheoryData<string, string, string, int, string> RawWriteCases { get; } = BuildRawWriteCases();

    public static TheoryData<string, string> IdempotencyCases { get; } = BuildIdempotencyCases();

    public static TheoryData<string, string> MalformedReadCases { get; } = BuildMalformedReadCases();

    [Theory]
    [MemberData(nameof(RawWriteCases))]
    public async Task Malformed_write_requests_are_bounded_safe_and_non_mutating(
        string adapter,
        string operation,
        string kind,
        int expectedStatus,
        string expectedCode)
    {
        await using var fixture = new ServiceFixture(adapter: adapter);
        var seeded = await SeedAsync(fixture, "raw-seed-" + operation);
        var candidate = CreateCandidate(fixture, seeded, operation, "raw-" + kind);
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        var body = Mutate(candidate, operation, kind);
        using var request = WriteRequest(candidate, body, operation, kind);
        using var response = await fixture.Client.SendAsync(request);

        await AssertProblemAsync(response, expectedStatus, expectedCode);
        await AssertUnchangedAsync(fixture, before);
        if (operation == "issue")
        {
            await AssertMissingAsync(fixture, candidate.ObjectId);
        }
    }

    [Theory]
    [InlineData("issue")]
    [InlineData("transfer")]
    [InlineData("revoke")]
    public async Task Oversized_body_is_rejected_before_deserialisation_or_register_mutation(string operation)
    {
        await using var fixture = new ServiceFixture();
        var seeded = await SeedAsync(fixture, "oversized-seed");
        var candidate = CreateCandidate(fixture, seeded, operation, "oversized-body");
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        using var request = WriteRequest(candidate, new byte[HttpRequestLimits.DefaultMaxBodyBytes + 1], operation, "valid");
        using var response = await fixture.Client.SendAsync(request);

        await AssertProblemAsync(response, 413, ErrorCode(operation));
        await AssertUnchangedAsync(fixture, before);
        await AssertMissingAsync(fixture, candidate.ObjectId, onlyForIssue: operation == "issue");
    }

    [Theory]
    [MemberData(nameof(IdempotencyCases))]
    public async Task Invalid_or_repeated_idempotency_headers_are_rejected_without_mutation(string operation, string kind)
    {
        await using var fixture = new ServiceFixture();
        var seeded = await SeedAsync(fixture, "idem-seed-" + operation);
        var candidate = CreateCandidate(fixture, seeded, operation, "idem-" + kind);
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        using var request = WriteRequest(candidate, candidate.Body, operation, "valid", includeIdempotencyKey: false);
        switch (kind)
        {
            case "missing":
                break;
            case "duplicate":
                request.Headers.TryAddWithoutValidation("Idempotency-Key", DuplicateIdempotencyKeys);
                break;
            default:
                var value = kind switch
                {
                    "empty" => string.Empty,
                    "whitespace" => "   ",
                    "leading_space" => " leading",
                    "trailing_space" => "trailing ",
                    "too_long" => new string('k', 257),
                    _ => throw new ArgumentOutOfRangeException(nameof(kind)),
                };
                request.Headers.TryAddWithoutValidation("Idempotency-Key", value);
                break;
        }
        using var response = await fixture.Client.SendAsync(request);

        await AssertProblemAsync(response, 400, ErrorCode(operation));
        await AssertUnchangedAsync(fixture, before);
        await AssertMissingAsync(fixture, candidate.ObjectId, onlyForIssue: operation == "issue");
    }

    [Theory]
    [InlineData("issue", "object")]
    [InlineData("issue", "event")]
    [InlineData("transfer", "event")]
    [InlineData("revoke", "event")]
    public async Task Invalid_signatures_are_rejected_before_any_register_write(string operation, string target)
    {
        await using var fixture = new ServiceFixture(TestRegisterMode.Counting);
        var seeded = await SeedAsync(fixture, "bad-signature-seed");
        var candidate = CreateCandidate(fixture, seeded, operation, "bad-signature");
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        byte[] body;
        if (operation == "issue")
        {
            var command = candidate.Issue!;
            command = target == "object"
                ? command with { Object = TamperObjectSignature(command.Object) }
                : command with { Event = TamperEventSignature(command.Event) };
            body = SyntheticJson.Issue(command);
        }
        else
        {
            body = SyntheticJson.Change(
                TamperEventSignature(operation == "transfer" ? candidate.Transfer!.Event : candidate.Revoke!.Event),
                operation == "transfer" ? candidate.Transfer!.ExpectedPreviousHash : candidate.Revoke!.ExpectedPreviousHash);
        }
        using var request = WriteRequest(candidate, body, operation, "valid");
        using var response = await fixture.Client.SendAsync(request);

        await AssertProblemAsync(response, 422, "invalid_signature");
        await AssertUnchangedAsync(fixture, before);
        Assert.Equal(1, fixture.Counting!.Issues);
        Assert.Equal(0, fixture.Counting.Transfers);
        Assert.Equal(0, fixture.Counting.Revocations);
        await AssertMissingAsync(fixture, candidate.ObjectId, onlyForIssue: operation == "issue");
    }

    [Theory]
    [InlineData("issue")]
    [InlineData("transfer")]
    [InlineData("revoke")]
    public async Task A_cryptographically_valid_signature_with_the_wrong_role_is_rejected(string operation)
    {
        await using var fixture = new ServiceFixture();
        var seeded = await SeedAsync(fixture, "wrong-role-seed");
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        Candidate candidate;
        switch (operation)
        {
            case "issue":
                var issue = fixture.Issue("wrong-role-issue", issuer: fixture.OwnerA);
                candidate = CreateCandidate(fixture, seeded, operation, "wrong-role-issue");
                candidate = candidate with { Issue = issue, Body = SyntheticJson.Issue(issue), ObjectId = issue.Object.ObjectId };
                break;
            case "transfer":
                var transfer = fixture.Transfer(seeded.Issue.Object, seeded.Head, fixture.Issuer, fixture.OwnerB, "wrong-role-transfer");
                candidate = CreateCandidate(fixture, seeded, operation, "wrong-role-transfer") with
                {
                    Transfer = transfer,
                    Body = SyntheticJson.Change(transfer.Event, transfer.ExpectedPreviousHash),
                };
                break;
            default:
                var revoke = SyntheticCommands.Revoke(seeded.Issue.Object, seeded.Head, fixture.OwnerA, "wrong-role-revoke");
                candidate = CreateCandidate(fixture, seeded, operation, "wrong-role-revoke") with
                {
                    Revoke = revoke,
                    Body = SyntheticJson.Change(revoke.Event, revoke.ExpectedPreviousHash),
                };
                break;
        }
        using var request = WriteRequest(candidate, candidate.Body, operation, "valid");
        using var response = await fixture.Client.SendAsync(request);

        await AssertProblemAsync(response, 422, "invalid_signature");
        await AssertUnchangedAsync(fixture, before);
        await AssertMissingAsync(fixture, candidate.ObjectId, onlyForIssue: operation == "issue");
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("not_yet_valid")]
    public async Task Issue_signatures_outside_the_key_validity_period_are_rejected(string validity)
    {
        var issuer = SyntheticKey.Create();
        var trusted = validity == "expired"
            ? Trusted(issuer, VdoTrustRoles.Issuer, "2020-01-01T00:00:00.000Z", "2021-01-01T00:00:00.000Z")
            : Trusted(issuer, VdoTrustRoles.Issuer, "2030-01-01T00:00:00.000Z", "2035-01-01T00:00:00.000Z");
        await using var fixture = new ServiceFixture(additionalTrustedKeys: [trusted]);
        var seeded = await SeedAsync(fixture, "validity-seed");
        var issue = fixture.Issue("invalid-validity-issue", issuer: issuer);
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        var candidate = CreateCandidate(fixture, seeded, "issue", "invalid-validity-issue") with
        {
            Issue = issue,
            Body = SyntheticJson.Issue(issue),
            ObjectId = issue.Object.ObjectId,
        };
        using var request = WriteRequest(candidate, candidate.Body, "issue", "valid");
        using var response = await fixture.Client.SendAsync(request);

        await AssertProblemAsync(response, 422, "invalid_signature");
        await AssertUnchangedAsync(fixture, before);
        await AssertMissingAsync(fixture, issue.Object.ObjectId);
    }

    [Fact]
    public async Task Transfer_signature_after_owner_key_expiry_is_rejected()
    {
        var owner = SyntheticKey.Create();
        await using var fixture = new ServiceFixture(additionalTrustedKeys:
        [
            Trusted(owner, VdoTrustRoles.Owner, "2020-01-01T00:00:00.000Z", "2026-03-04T10:15:31.500Z"),
        ]);
        var issue = fixture.Issue("expired-owner-issue", owner: owner);
        using (var issueResponse = await fixture.IssueAsync(issue)) { Assert.Equal(HttpStatusCode.Created, issueResponse.StatusCode); }
        var head = await fixture.HeadAsync(issue.Object.ObjectId);
        var before = await SnapshotAsync(fixture, issue.Object.ObjectId);
        var transfer = fixture.Transfer(issue.Object, head, owner, fixture.OwnerB, "expired-owner-transfer");

        using var response = await fixture.TransferAsync(issue.Object.ObjectId, transfer);
        await AssertProblemAsync(response, 422, "invalid_signature");
        await AssertUnchangedAsync(fixture, before);
    }

    [Fact]
    public async Task Revoke_signature_after_issuer_key_expiry_is_rejected()
    {
        var issuer = SyntheticKey.Create();
        await using var fixture = new ServiceFixture(additionalTrustedKeys:
        [
            Trusted(issuer, VdoTrustRoles.Issuer, "2020-01-01T00:00:00.000Z", "2026-03-04T10:15:31.500Z"),
        ]);
        var issue = fixture.Issue("expired-revoker-issue", issuer: issuer);
        using (var issueResponse = await fixture.IssueAsync(issue)) { Assert.Equal(HttpStatusCode.Created, issueResponse.StatusCode); }
        var head = await fixture.HeadAsync(issue.Object.ObjectId);
        var before = await SnapshotAsync(fixture, issue.Object.ObjectId);
        var revoke = SyntheticCommands.Revoke(issue.Object, head, issuer, "expired-revoker-revoke");

        using var response = await fixture.RevokeAsync(issue.Object.ObjectId, revoke);
        await AssertProblemAsync(response, 422, "invalid_signature");
        await AssertUnchangedAsync(fixture, before);
    }

    [Theory]
    [InlineData("transfer", 422, "invalid_event")]
    [InlineData("revoke", 422, "invalid_event")]
    public async Task Stale_sequence_numbers_are_rejected_without_mutation(string operation, int status, string code)
    {
        await using var fixture = new ServiceFixture();
        var seeded = await SeedAsync(fixture, "stale-sequence-seed");
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        if (operation == "transfer")
        {
            var command = fixture.Transfer(seeded.Issue.Object, seeded.Head, fixture.OwnerA, fixture.OwnerB, "stale-transfer-sequence");
            var changed = Resign(command.Event with { Sequence = seeded.Head.Sequence }, fixture.OwnerA);
            using var response = await fixture.TransferAsync(seeded.Issue.Object.ObjectId, command with { Event = changed });
            await AssertProblemAsync(response, status, code);
        }
        else
        {
            var command = fixture.Revoke(seeded.Issue.Object, seeded.Head, "stale-revoke-sequence");
            var changed = Resign(command.Event with { Sequence = seeded.Head.Sequence }, fixture.Issuer);
            using var response = await fixture.RevokeAsync(seeded.Issue.Object.ObjectId, command with { Event = changed });
            await AssertProblemAsync(response, status, code);
        }
        await AssertUnchangedAsync(fixture, before);
    }

    [Theory]
    [InlineData("transfer", "conflicting_transfer")]
    [InlineData("revoke", "stale_head")]
    public async Task A_stale_head_is_rejected_after_a_competing_write(string operation, string expectedCode)
    {
        await using var fixture = new ServiceFixture();
        var seeded = await SeedAsync(fixture, "stale-head-seed");
        var staleTransfer = fixture.Transfer(seeded.Issue.Object, seeded.Head, fixture.OwnerA, fixture.OwnerC, "stale-head-" + operation);
        if (operation == "transfer")
        {
            var winner = fixture.Transfer(seeded.Issue.Object, seeded.Head, fixture.OwnerA, fixture.OwnerB, "winning-transfer");
            using (var response = await fixture.TransferAsync(seeded.Issue.Object.ObjectId, winner)) { Assert.Equal(HttpStatusCode.Created, response.StatusCode); }
            var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
            using var rejected = await fixture.TransferAsync(seeded.Issue.Object.ObjectId, staleTransfer);
            await AssertProblemAsync(rejected, 409, expectedCode);
            await AssertUnchangedAsync(fixture, before);
        }
        else
        {
            var staleRevoke = fixture.Revoke(seeded.Issue.Object, seeded.Head, "stale-head-revoke");
            var winner = fixture.Transfer(seeded.Issue.Object, seeded.Head, fixture.OwnerA, fixture.OwnerB, "winning-before-revoke");
            using (var response = await fixture.TransferAsync(seeded.Issue.Object.ObjectId, winner)) { Assert.Equal(HttpStatusCode.Created, response.StatusCode); }
            var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
            using var rejected = await fixture.RevokeAsync(seeded.Issue.Object.ObjectId, staleRevoke);
            await AssertProblemAsync(rejected, 409, expectedCode);
            await AssertUnchangedAsync(fixture, before);
        }
    }

    [Theory]
    [InlineData("issue")]
    [InlineData("transfer")]
    [InlineData("revoke")]
    public async Task Replayed_idempotency_key_with_another_command_conflicts_without_mutation(string operation)
    {
        await using var fixture = new ServiceFixture();
        var seeded = await SeedAsync(fixture, "replay-seed");
        switch (operation)
        {
            case "issue":
            {
                var repeated = fixture.Issue("replay-conflict-issue");
                using (var first = await fixture.IssueAsync(repeated)) { Assert.Equal(HttpStatusCode.Created, first.StatusCode); }
                var beforeIssue = await SnapshotAsync(fixture, repeated.Object.ObjectId);
                var other = fixture.Issue("replay-conflict-issue");
                using var conflict = await fixture.IssueAsync(other);
                await AssertProblemAsync(conflict, 409, "idempotency_conflict");
                await AssertUnchangedAsync(fixture, beforeIssue);
                await AssertMissingAsync(fixture, other.Object.ObjectId);
                break;
            }
            case "transfer":
            {
                var firstTransfer = fixture.Transfer(seeded.Issue.Object, seeded.Head, fixture.OwnerA, fixture.OwnerB, "replay-transfer");
                using (var first = await fixture.TransferAsync(seeded.Issue.Object.ObjectId, firstTransfer)) { Assert.Equal(HttpStatusCode.Created, first.StatusCode); }
                var beforeTransfer = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
                var otherTransfer = fixture.Transfer(seeded.Issue.Object, seeded.Head, fixture.OwnerA, fixture.OwnerC, "replay-transfer");
                using var transferConflict = await fixture.TransferAsync(seeded.Issue.Object.ObjectId, otherTransfer);
                await AssertProblemAsync(transferConflict, 409, "idempotency_conflict");
                await AssertUnchangedAsync(fixture, beforeTransfer);
                break;
            }
            default:
            {
                var firstRevoke = fixture.Revoke(seeded.Issue.Object, seeded.Head, "replay-revoke");
                using (var first = await fixture.RevokeAsync(seeded.Issue.Object.ObjectId, firstRevoke)) { Assert.Equal(HttpStatusCode.Created, first.StatusCode); }
                var beforeRevoke = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
                var otherRevoke = fixture.Revoke(seeded.Issue.Object, seeded.Head, "replay-revoke") with
                {
                    Event = Resign(firstRevoke.Event with { Reason = new EventReason("other_reason", "Synthetic replay conflict") }, fixture.Issuer),
                };
                using var revokeConflict = await fixture.RevokeAsync(seeded.Issue.Object.ObjectId, otherRevoke);
                await AssertProblemAsync(revokeConflict, 409, "idempotency_conflict");
                await AssertUnchangedAsync(fixture, beforeRevoke);
                break;
            }
        }
    }

    [Theory]
    [InlineData("transfer")]
    [InlineData("revoke")]
    public async Task Writes_to_unknown_objects_return_not_found_without_creating_state(string operation)
    {
        await using var fixture = new ServiceFixture();
        var seeded = await SeedAsync(fixture, "unknown-write-seed");
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        var unknown = fixture.Issue("unknown-write-object");
        var unknownHead = new HeadRecord(0, unknown.Event.EventHash, "active", unknown.Object.Owner, FinalityStatus.Final);
        if (operation == "transfer")
        {
            var transfer = fixture.Transfer(unknown.Object, unknownHead, fixture.OwnerA, fixture.OwnerB, "unknown-object-transfer");
            using var response = await fixture.TransferAsync(unknown.Object.ObjectId, transfer);
            await AssertProblemAsync(response, 404, "not_found");
        }
        else
        {
            var revoke = fixture.Revoke(unknown.Object, unknownHead, "unknown-object-revoke");
            using var response = await fixture.RevokeAsync(unknown.Object.ObjectId, revoke);
            await AssertProblemAsync(response, 404, "not_found");
        }
        await AssertUnchangedAsync(fixture, before);
        await AssertMissingAsync(fixture, unknown.Object.ObjectId);
    }

    [Theory]
    [MemberData(nameof(MalformedReadCases))]
    public async Task Malformed_and_injected_route_ids_are_rejected_consistently_for_every_read(string suffix, string id)
    {
        await using var fixture = new ServiceFixture();
        var seeded = await SeedAsync(fixture, "bad-route-seed");
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        using var response = await fixture.Client.GetAsync($"/v1/objects/{id}{suffix}");

        await AssertProblemAsync(response, 400, "invalid_object");
        await AssertUnchangedAsync(fixture, before);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/head")]
    [InlineData("/history")]
    [InlineData("/proof")]
    public async Task Unknown_object_ids_return_not_found_for_every_read(string suffix)
    {
        await using var fixture = new ServiceFixture();
        var seeded = await SeedAsync(fixture, "unknown-read-seed");
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        var unknown = Guid.NewGuid();
        using var response = await fixture.Client.GetAsync($"/v1/objects/{unknown:D}{suffix}");

        await AssertProblemAsync(response, 404, "not_found");
        await AssertUnchangedAsync(fixture, before);
    }

    [Theory]
    [InlineData("/v1/register")]
    [InlineData("")]
    [InlineData("/head")]
    [InlineData("/proof")]
    public async Task Unknown_query_fields_are_rejected_on_resources_without_a_query_schema(string path)
    {
        await using var fixture = new ServiceFixture();
        var seeded = await SeedAsync(fixture, "unknown-query-seed");
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        var target = path.StartsWith("/v1/", StringComparison.Ordinal)
            ? path + "?unknown=1"
            : $"/v1/objects/{seeded.Issue.Object.ObjectId:D}{path}?unknown=1";
        using var response = await fixture.Client.GetAsync(target);

        await AssertProblemAsync(response, 400, "invalid_object");
        await AssertUnchangedAsync(fixture, before);
    }

    [Theory]
    [InlineData("after_sequence=00&limit=100")]
    [InlineData("after_sequence=%2B0&limit=100")]
    [InlineData("after_sequence=0&limit=010")]
    [InlineData("after_sequence=-2&limit=100")]
    [InlineData("after_sequence=0&limit=0")]
    [InlineData("after_sequence=0&limit=1001")]
    [InlineData("after_sequence=zero&limit=100")]
    [InlineData("after_sequence=0&limit=1.0")]
    [InlineData("after_sequence=0&after_sequence=1&limit=100")]
    [InlineData("after_sequence=0&limit=1&limit=2")]
    [InlineData("after_sequence=0&unknown=1")]
    [InlineData("after_sequence=9223372036854775808&limit=100")]
    [InlineData("after_sequence=&limit=100")]
    [InlineData("after_sequence=0&limit=")]
    public async Task Non_canonical_or_unknown_history_query_fields_are_rejected(string query)
    {
        await using var fixture = new ServiceFixture();
        var seeded = await SeedAsync(fixture, "bad-query-seed");
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        using var response = await fixture.Client.GetAsync($"/v1/objects/{seeded.Issue.Object.ObjectId:D}/history?{query}");

        await AssertProblemAsync(response, 400, "invalid_event");
        await AssertUnchangedAsync(fixture, before);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("scootercoin")]
    [InlineData("fabric")]
    public async Task Concurrent_competing_transfers_have_exactly_one_winner_on_every_adapter(string adapter)
    {
        await using var fixture = new ServiceFixture(adapter: adapter);
        var seeded = await SeedAsync(fixture, "adversarial-race-seed");
        var first = fixture.Transfer(seeded.Issue.Object, seeded.Head, fixture.OwnerA, fixture.OwnerB, "adversarial-race-b");
        var second = fixture.Transfer(seeded.Issue.Object, seeded.Head, fixture.OwnerA, fixture.OwnerC, "adversarial-race-c");
        var responses = await Task.WhenAll(
            fixture.TransferAsync(seeded.Issue.Object.ObjectId, first),
            fixture.TransferAsync(seeded.Issue.Object.ObjectId, second));
        using (responses[0])
        using (responses[1])
        {
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
            var loser = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
            await AssertProblemAsync(loser, 409, "conflicting_transfer");
            var history = await fixture.HistoryAsync(seeded.Issue.Object.ObjectId);
            Assert.Equal(2, history.Count);
            using var health = await fixture.Client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }
    }

    [Theory]
    [InlineData("HttpLimits:MaxBodyBytes", "2048", 413)]
    [InlineData("HttpLimits:MaxJsonDepth", "4", 400)]
    [InlineData("HttpLimits:MaxStringLength", "128", 400)]
    [InlineData("HttpLimits:MaxCollectionSize", "16", 400)]
    public async Task Each_configured_http_limit_is_enforced_from_one_settings_source(string setting, string value, int expectedStatus)
    {
        await using var fixture = new ServiceFixture(additionalConfiguration: new Dictionary<string, string?> { [setting] = value });
        var seeded = await SeedAsync(fixture, "configured-limit-seed");
        var candidate = CreateCandidate(fixture, seeded, "issue", "configured-limit");
        var root = JsonNode.Parse(candidate.Body)!.AsObject();
        switch (setting)
        {
            case "HttpLimits:MaxBodyBytes":
                root["object"]!["claims"]!["padding"] = new string('b', 256);
                break;
            case "HttpLimits:MaxJsonDepth":
                root["object"]!["claims"]!["nested"] = Nested(8);
                break;
            case "HttpLimits:MaxStringLength":
                root["object"]!["claims"]!["oversized"] = new string('s', 129);
                break;
            case "HttpLimits:MaxCollectionSize":
                for (var index = 0; index < 17; index++) { root["object"]!["claims"]!["item" + index] = index; }
                break;
        }
        candidate = candidate with { Body = JsonSerializer.SerializeToUtf8Bytes(root) };
        var before = await SnapshotAsync(fixture, seeded.Issue.Object.ObjectId);
        using var request = WriteRequest(candidate, candidate.Body, "issue", "valid");
        using var response = await fixture.Client.SendAsync(request);

        await AssertProblemAsync(response, expectedStatus, "invalid_object");
        await AssertUnchangedAsync(fixture, before);
        await AssertMissingAsync(fixture, candidate.ObjectId);
    }

    [Theory]
    [InlineData("HttpLimits:MaxBodyBytes", "0")]
    [InlineData("HttpLimits:MaxJsonDepth", "65")]
    [InlineData("HttpLimits:MaxStringLength", "1.5")]
    [InlineData("HttpLimits:MaxCollectionSize", "-1")]
    [InlineData("HttpLimits:TimeoutSeconds", "301")]
    public void Invalid_http_limit_configuration_fails_fast(string setting, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [setting] = value })
            .Build();
        var exception = Assert.Throws<ServiceConfigurationException>(() => HttpRequestLimits.Load(configuration));
        Assert.Equal("VDO_CONFIG_HTTP_LIMIT_INVALID", exception.Code);
    }

    [Fact]
    public async Task Request_timeout_returns_safe_problem_details_and_service_remains_responsive()
    {
        await using var fixture = new ServiceFixture(
            configureServices: services =>
            {
                services.RemoveAll<IRegister>();
                services.AddSingleton<IRegister>(provider => new DelayingRegister(provider.GetRequiredService<Vdo.Register.Memory.MemoryRegister>()));
            },
            additionalConfiguration: new Dictionary<string, string?> { ["HttpLimits:TimeoutSeconds"] = "1" });
        var seeded = await SeedAsync(fixture, "timeout-seed");
        var before = await SnapshotDirectAsync(fixture, seeded.Issue.Object.ObjectId);
        using var response = await fixture.Client.GetAsync($"/v1/objects/{seeded.Issue.Object.ObjectId:D}");

        await AssertProblemAsync(response, 408, "internal");
        using var health = await fixture.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        var after = await SnapshotDirectAsync(fixture, seeded.Issue.Object.ObjectId);
        Assert.Equal(before.Head, after.Head);
        Assert.Equal(before.History, after.History);
    }

    [Fact]
    public async Task Unexpected_adapter_exception_never_leaks_paths_credentials_or_key_material()
    {
        const string secret = "Server=127.0.0.1;Password=synthetic-secret;PrivateKey=C:\\secret\\key.pem";
        await using var fixture = new ServiceFixture(configureServices: services =>
        {
            services.RemoveAll<IRegister>();
            services.AddSingleton<IRegister>(provider => new ThrowingRegister(
                provider.GetRequiredService<Vdo.Register.Memory.MemoryRegister>(),
                new InvalidOperationException(secret)));
        });
        var seeded = await SeedAsync(fixture, "exception-seed");
        var before = await SnapshotDirectAsync(fixture, seeded.Issue.Object.ObjectId);
        using var response = await fixture.Client.GetAsync($"/v1/objects/{seeded.Issue.Object.ObjectId:D}");
        var body = await AssertProblemAsync(response, 500, "internal");

        Assert.DoesNotContain("synthetic-secret", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Password=", body, StringComparison.Ordinal);
        Assert.DoesNotContain("key.pem", body, StringComparison.Ordinal);
        var after = await SnapshotDirectAsync(fixture, seeded.Issue.Object.ObjectId);
        Assert.Equal(before.Head, after.Head);
        Assert.Equal(before.History, after.History);
        using var health = await fixture.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task Additional_event_signatures_enforce_compromise_time_before_register_write()
    {
        var compromisedCosigner = SyntheticKey.Create();
        var validCosigner = SyntheticKey.Create();
        await using var fixture = new ServiceFixture(
            TestRegisterMode.Counting,
            additionalTrustedKeys:
            [
                TrustedWithCompromise(compromisedCosigner, "2026-03-04T10:15:32.123Z"),
                TrustedWithCompromise(validCosigner, null),
            ],
            trustArchiveFormat: VdoTrustArchive.FormatV2);
        var seeded = await SeedAsync(fixture, "compromised-cosigner-seed");
        var transfer = fixture.Transfer(
            seeded.Issue.Object, seeded.Head, fixture.OwnerA, fixture.OwnerB, "compromised-cosigner-transfer");
        var signer = new VdoSigner();
        var compromisedTransfer = transfer with
        {
            Event = transfer.Event with
            {
                Signatures =
                [
                    transfer.Event.Signatures[0],
                    signer.SignEventHash(
                        Base64Url.DecodeHash(transfer.Event.EventHash),
                        compromisedCosigner.Public,
                        compromisedCosigner.PrivateKey),
                ],
            },
        };

        using var rejected = await fixture.TransferAsync(seeded.Issue.Object.ObjectId, compromisedTransfer);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal("invalid_signature", (await rejected.Content.ReadProblemAsync()).GetProperty("code").GetString());
        Assert.Equal(0, fixture.Counting!.Transfers);
        Assert.Single(await fixture.HistoryAsync(seeded.Issue.Object.ObjectId));

        var validTransfer = transfer with
        {
            IdempotencyKey = "valid-cosigner-transfer",
            Event = transfer.Event with
            {
                Signatures =
                [
                    transfer.Event.Signatures[0],
                    signer.SignEventHash(
                        Base64Url.DecodeHash(transfer.Event.EventHash),
                        validCosigner.Public,
                        validCosigner.PrivateKey),
                ],
            },
        };
        using var accepted = await fixture.TransferAsync(seeded.Issue.Object.ObjectId, validTransfer);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        Assert.Equal(2, (await fixture.HistoryAsync(seeded.Issue.Object.ObjectId)).Count);
    }

    [Fact]
    public async Task Register_unavailable_returns_safe_service_unavailable_problem()
    {
        await using var fixture = new ServiceFixture(configureServices: services =>
        {
            services.RemoveAll<IRegister>();
            services.AddSingleton<IRegister>(provider => new ThrowingRegister(
                provider.GetRequiredService<Vdo.Register.Memory.MemoryRegister>(),
                new RegisterException(RegisterErrorCodes.RegisterUnavailable)));
        });
        var seeded = await SeedAsync(fixture, "unavailable-seed");

        using var response = await fixture.Client.GetAsync($"/v1/objects/{seeded.Issue.Object.ObjectId:D}");

        await AssertProblemAsync(response, 503, "register_unavailable");
        using var health = await fixture.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    private static TheoryData<string, string, string, int, string> BuildRawWriteCases()
    {
        var cases = new TheoryData<string, string, string, int, string>();
        var specifications = new[]
        {
            ("wrong_content_type", 415, "unsupported_media_type"),
            ("wrong_charset", 415, "unsupported_media_type"),
            ("missing_content_type", 415, "unsupported_media_type"),
            ("empty_body", 400, (string?)null),
            ("invalid_json", 400, (string?)null),
            ("duplicate_envelope_keys", 400, (string?)null),
            ("duplicate_model_keys", 400, (string?)null),
            ("trailing_comma", 400, (string?)null),
            ("non_object", 400, (string?)null),
            ("utf8_bom", 400, (string?)null),
            ("invalid_unicode", 400, (string?)null),
            ("oversized_string", 400, (string?)null),
            ("oversized_array", 400, (string?)null),
            ("excessive_depth", 400, (string?)null),
            ("unknown_envelope_field", 400, (string?)null),
            ("wrong_envelope_type", 400, (string?)null),
            ("unknown_model_field", 422, (string?)null),
            ("wrong_model_type", 422, (string?)null),
            ("noncanonical_number", 422, (string?)null),
        };
        foreach (var adapter in Adapters)
        foreach (var operation in WriteOperations)
        foreach (var (kind, status, code) in specifications)
        {
            cases.Add(adapter, operation, kind, status, code ?? (kind == "noncanonical_number" ? "invalid_event" : ErrorCode(operation)));
        }
        return cases;
    }

    private static TheoryData<string, string> BuildIdempotencyCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var operation in WriteOperations)
        foreach (var kind in IdempotencyKinds)
        {
            cases.Add(operation, kind);
        }
        return cases;
    }

    private static TheoryData<string, string> BuildMalformedReadCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var suffix in ReadSuffixes)
        foreach (var id in new[] { "not-a-guid", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", "..%2Fsecret", "11111111-1111-4111-8111-111111111111%2F..%2Fsecret", "%2500" })
        {
            cases.Add(suffix, id == "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa" ? id.ToUpperInvariant() : id);
        }
        return cases;
    }

    private static async Task<Seeded> SeedAsync(ServiceFixture fixture, string key)
    {
        var issue = fixture.Issue(key);
        using var response = await fixture.IssueAsync(issue);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return new Seeded(issue, await fixture.HeadAsync(issue.Object.ObjectId));
    }

    private static Candidate CreateCandidate(ServiceFixture fixture, Seeded seeded, string operation, string key)
    {
        switch (operation)
        {
            case "issue":
                var issue = fixture.Issue(key);
                return new Candidate("/v1/objects", key, issue.Object.ObjectId, SyntheticJson.Issue(issue), Issue: issue);
            case "transfer":
                var transfer = fixture.Transfer(seeded.Issue.Object, seeded.Head, fixture.OwnerA, fixture.OwnerB, key);
                return new Candidate(
                    $"/v1/objects/{seeded.Issue.Object.ObjectId:D}/transfers",
                    key,
                    seeded.Issue.Object.ObjectId,
                    SyntheticJson.Change(transfer.Event, transfer.ExpectedPreviousHash),
                    Transfer: transfer);
            case "revoke":
                var revoke = fixture.Revoke(seeded.Issue.Object, seeded.Head, key);
                return new Candidate(
                    $"/v1/objects/{seeded.Issue.Object.ObjectId:D}/revocations",
                    key,
                    seeded.Issue.Object.ObjectId,
                    SyntheticJson.Change(revoke.Event, revoke.ExpectedPreviousHash),
                    Revoke: revoke);
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static byte[] Mutate(Candidate candidate, string operation, string kind)
    {
        if (kind is "empty_body") { return []; }
        if (kind is "invalid_json") { return Encoding.UTF8.GetBytes("{not-json"); }
        if (kind is "non_object") { return Encoding.UTF8.GetBytes("[]"); }
        if (kind is "duplicate_envelope_keys")
        {
            return Encoding.UTF8.GetBytes(operation == "issue"
                ? "{\"object\":null,\"object\":null,\"event\":null}"
                : "{\"event\":null,\"event\":null,\"expected_previous_hash\":\"x\"}");
        }
        if (kind is "trailing_comma")
        {
            return Encoding.UTF8.GetBytes(operation == "issue"
                ? "{\"object\":{},\"event\":{},}"
                : "{\"event\":{},\"expected_previous_hash\":\"x\",}");
        }
        if (kind is "utf8_bom") { return [0xef, 0xbb, 0xbf, .. candidate.Body]; }
        if (kind is "invalid_unicode")
        {
            return Encoding.UTF8.GetBytes("{\"invalid_unicode\":\"\\uD800\"," + Encoding.UTF8.GetString(candidate.Body)[1..]);
        }
        if (kind is "excessive_depth")
        {
            var nested = new string('[', HttpRequestLimits.DefaultMaxJsonDepth + 2) + "0" +
                new string(']', HttpRequestLimits.DefaultMaxJsonDepth + 2);
            return Encoding.UTF8.GetBytes("{\"nested\":" + nested + "," + Encoding.UTF8.GetString(candidate.Body)[1..]);
        }
        if (kind is "noncanonical_number")
        {
            var sequence = operation == "issue" ? "0" : "1";
            var text = Encoding.UTF8.GetString(candidate.Body).Replace(
                "\"sequence\":" + sequence,
                "\"sequence\":" + sequence + ".0",
                StringComparison.Ordinal);
            return Encoding.UTF8.GetBytes(text);
        }
        if (kind is "duplicate_model_keys")
        {
            var text = Encoding.UTF8.GetString(candidate.Body).Replace(
                "\"event_version\":1",
                "\"event_version\":1,\"event_version\":1",
                StringComparison.Ordinal);
            return Encoding.UTF8.GetBytes(text);
        }

        var root = JsonNode.Parse(candidate.Body)!.AsObject();
        switch (kind)
        {
            case "oversized_string" when operation == "issue":
                root["object"]!["claims"]!["oversized"] = new string('s', HttpRequestLimits.DefaultMaxStringLength + 1);
                break;
            case "oversized_string":
                root["expected_previous_hash"] = new string('s', HttpRequestLimits.DefaultMaxStringLength + 1);
                break;
            case "oversized_array" when operation == "issue":
                root["object"]!["claims"]!["oversized"] = LargeArray();
                break;
            case "oversized_array":
                root["event"]!["signatures"] = LargeArray();
                break;
            case "unknown_envelope_field":
                root["unknown"] = true;
                break;
            case "wrong_envelope_type":
                root["event"] = new JsonArray();
                break;
            case "unknown_model_field" when operation == "issue":
                root["object"]!["unknown"] = true;
                break;
            case "unknown_model_field":
                root["event"]!["unknown"] = true;
                break;
            case "wrong_model_type" when operation == "issue":
                root["object"]!["object_id"] = 7;
                break;
            case "wrong_model_type":
                root["event"]!["object_id"] = 7;
                break;
            case "valid" or "wrong_content_type" or "wrong_charset" or "missing_content_type":
                return candidate.Body;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }

    private static HttpRequestMessage WriteRequest(
        Candidate candidate,
        byte[] body,
        string operation,
        string kind,
        bool includeIdempotencyKey = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, candidate.Path);
        if (includeIdempotencyKey)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", candidate.IdempotencyKey);
        }
        request.Content = new ByteArrayContent(body);
        if (kind != "missing_content_type")
        {
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(kind switch
            {
                "wrong_content_type" => "text/plain",
                "wrong_charset" => "application/json; charset=utf-16",
                _ => "application/json",
            });
        }
        return request;
    }

    private static async Task<string> AssertProblemAsync(HttpResponseMessage response, int status, string code)
    {
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var text = Encoding.UTF8.GetString(bytes);
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        Assert.Equal("about:blank", root.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("title").GetString()));
        Assert.Equal(status, root.GetProperty("status").GetInt32());
        Assert.Equal(code, root.GetProperty("code").GetString());
        foreach (var forbidden in new[] { "stacktrace", "stack_trace", "exception", "private_key", "connectionstring", "password=", "server=", "-----begin", "g:\\", "c:\\", "/src/vdo." })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }

    private static async Task<Snapshot> SnapshotAsync(ServiceFixture fixture, Guid objectId)
    {
        var head = await fixture.HeadAsync(objectId);
        var history = await fixture.HistoryAsync(objectId);
        return new Snapshot(objectId, head, string.Join(";", history.Select(item => item.Sequence + ":" + item.EventHash)));
    }

    private static async Task<Snapshot> SnapshotDirectAsync(ServiceFixture fixture, Guid objectId)
    {
        var inner = fixture.Factory.Services.GetRequiredService<Vdo.Register.Memory.MemoryRegister>();
        var head = await inner.GetHead(objectId);
        var history = await inner.GetHistory(objectId, -1, 1000);
        return new Snapshot(objectId, head, string.Join(";", history.Events.Select(item => item.Sequence + ":" + item.EventHash)));
    }

    private static async Task AssertUnchangedAsync(ServiceFixture fixture, Snapshot before)
    {
        var after = await SnapshotAsync(fixture, before.ObjectId);
        Assert.Equal(before.Head, after.Head);
        Assert.Equal(before.History, after.History);
        using var health = await fixture.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    private static async Task AssertMissingAsync(ServiceFixture fixture, Guid objectId, bool onlyForIssue = true)
    {
        if (!onlyForIssue) { return; }
        using var response = await fixture.Client.GetAsync($"/v1/objects/{objectId:D}/head");
        await AssertProblemAsync(response, 404, "not_found");
    }

    private static VdoObject TamperObjectSignature(VdoObject value) => value with
    {
        IssuerSignature = value.IssuerSignature with { Value = Base64Url.Encode(new byte[64]) },
    };

    private static VdoHistoryEvent TamperEventSignature(VdoHistoryEvent value) => value with
    {
        Signatures = [value.Signatures[0] with { Value = Base64Url.Encode(new byte[64]) }],
    };

    private static VdoHistoryEvent Resign(VdoHistoryEvent value, SyntheticKey actor)
    {
        var signer = new VdoSigner();
        var unsigned = value with
        {
            EventHash = Base64Url.Encode(new byte[32]),
            Signatures = [new Signature(actor.Public.Suite, actor.Public.KeyId, Base64Url.Encode(new byte[64]))],
        };
        var withHash = unsigned with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(unsigned)) };
        return withHash with { Signatures = [signer.SignEvent(withHash, actor.PrivateKey)] };
    }

    private static VdoTrustedKey Trusted(SyntheticKey key, string role, string from, string to) => new(
        key.Public.KeyId,
        key.Public.Suite,
        key.Public.PublicKey,
        role,
        "*",
        VdoTime.Parse(from),
        VdoTime.Parse(to),
        null);

    private static VdoTrustedKey TrustedWithCompromise(SyntheticKey key, string? compromisedFrom) => new(
        key.Public.KeyId,
        key.Public.Suite,
        key.Public.PublicKey,
        VdoTrustRoles.Owner,
        "*",
        VdoTime.Parse("2020-01-01T00:00:00.000Z"),
        VdoTime.Parse("2035-01-01T00:00:00.000Z"),
        null,
        compromisedFrom is null ? null : VdoTime.Parse(compromisedFrom));

    private static JsonArray LargeArray()
    {
        var array = new JsonArray();
        for (var index = 0; index < HttpRequestLimits.DefaultMaxCollectionSize + 1; index++) { array.Add(index); }
        return array;
    }

    private static JsonNode Nested(int depth)
    {
        JsonNode value = new JsonObject { ["leaf"] = true };
        for (var index = 0; index < depth; index++) { value = new JsonArray(value); }
        return value;
    }

    private static string ErrorCode(string operation) => operation == "issue" ? "invalid_object" : "invalid_event";

    private sealed record Seeded(IssueCommand Issue, HeadRecord Head);

    private sealed record Candidate(
        string Path,
        string IdempotencyKey,
        Guid ObjectId,
        byte[] Body,
        IssueCommand? Issue = null,
        TransferCommand? Transfer = null,
        RevokeCommand? Revoke = null);

    private sealed record Snapshot(Guid ObjectId, HeadRecord Head, string History);

    private sealed class DelayingRegister(IRegister inner) : RegisterDecorator(inner)
    {
        public override async Task<ObjectRecord> GetObject(Guid objectId, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }
    }

    private sealed class ThrowingRegister(IRegister inner, Exception exception) : RegisterDecorator(inner)
    {
        public override Task<ObjectRecord> GetObject(Guid objectId, CancellationToken cancellationToken = default) =>
            Task.FromException<ObjectRecord>(exception);
    }
}
