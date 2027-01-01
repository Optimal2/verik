// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Text.Json;

namespace Vdo.Service.Tests;

public sealed class ServiceLanguageTests
{
    [Fact]
    public async Task Problem_title_honours_accept_language_without_changing_the_problem_contract()
    {
        await using var fixture = new ServiceFixture();
        using var defaultResponse = await InvalidObjectIdAsync(fixture, null);
        using var englishResponse = await InvalidObjectIdAsync(fixture, "en");
        using var swedishResponse = await InvalidObjectIdAsync(fixture, "sv");

        var defaultBody = await defaultResponse.Content.ReadAsStringAsync();
        var englishBody = await englishResponse.Content.ReadAsStringAsync();
        Assert.Equal(defaultBody, englishBody);
        Assert.Equal(HttpStatusCode.BadRequest, defaultResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, swedishResponse.StatusCode);
        using var englishProblem = JsonDocument.Parse(englishBody);
        using var swedishProblem = JsonDocument.Parse(await swedishResponse.Content.ReadAsStringAsync());
        Assert.Equal("The object id must be a lowercase canonical UUID.", englishProblem.RootElement.GetProperty("title").GetString());
        Assert.Equal("Objekt-ID:t måste vara ett kanoniskt UUID med gemener.", swedishProblem.RootElement.GetProperty("title").GetString());
        Assert.Equal(englishProblem.RootElement.GetProperty("type").GetString(), swedishProblem.RootElement.GetProperty("type").GetString());
        Assert.Equal(englishProblem.RootElement.GetProperty("status").GetInt32(), swedishProblem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("invalid_object", englishProblem.RootElement.GetProperty("code").GetString());
        Assert.Equal("invalid_object", swedishProblem.RootElement.GetProperty("code").GetString());
        Assert.Equal(
            englishProblem.RootElement.EnumerateObject().Select(property => property.Name),
            swedishProblem.RootElement.EnumerateObject().Select(property => property.Name));
    }

    [Theory]
    [InlineData("sv-SE", "Objekt-ID:t måste vara ett kanoniskt UUID med gemener.")]
    [InlineData("en;q=0.2, sv;q=0.9", "Objekt-ID:t måste vara ett kanoniskt UUID med gemener.")]
    [InlineData("sv;q=0, en", "The object id must be a lowercase canonical UUID.")]
    [InlineData("de", "The object id must be a lowercase canonical UUID.")]
    public async Task Language_ranges_quality_and_fallback_keep_english_as_default(string acceptLanguage, string expectedTitle)
    {
        await using var fixture = new ServiceFixture();
        using var response = await InvalidObjectIdAsync(fixture, acceptLanguage);
        var problem = await response.Content.ReadProblemAsync();
        Assert.Equal(expectedTitle, problem.GetProperty("title").GetString());
        Assert.Equal("invalid_object", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Register_error_title_is_translated_without_changing_status_or_stable_code()
    {
        await using var fixture = new ServiceFixture();
        var issue = fixture.Issue("language-old-owner");
        using (var response = await fixture.IssueAsync(issue)) { Assert.Equal(HttpStatusCode.Created, response.StatusCode); }
        var first = fixture.Transfer(issue.Object, await fixture.HeadAsync(issue.Object.ObjectId), fixture.OwnerA, fixture.OwnerB, "language-first");
        using (var response = await fixture.TransferAsync(issue.Object.ObjectId, first)) { Assert.Equal(HttpStatusCode.Created, response.StatusCode); }
        var rejectedTransfer = fixture.Transfer(
            issue.Object,
            await fixture.HeadAsync(issue.Object.ObjectId),
            fixture.OwnerA,
            fixture.OwnerC,
            "language-old-owner-rejected");

        using var english = await TransferWithLanguageAsync(fixture, issue.Object.ObjectId, rejectedTransfer, "en");
        using var swedish = await TransferWithLanguageAsync(fixture, issue.Object.ObjectId, rejectedTransfer, "sv");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, english.StatusCode);
        Assert.Equal(english.StatusCode, swedish.StatusCode);
        var englishProblem = await english.Content.ReadProblemAsync();
        var swedishProblem = await swedish.Content.ReadProblemAsync();
        Assert.Equal("The transfer actor is not the current owner.", englishProblem.GetProperty("title").GetString());
        Assert.Equal("Aktören för överlåtelsen är inte den aktuella innehavaren.", swedishProblem.GetProperty("title").GetString());
        Assert.Equal("wrong_owner", englishProblem.GetProperty("code").GetString());
        Assert.Equal("wrong_owner", swedishProblem.GetProperty("code").GetString());
    }

    private static Task<HttpResponseMessage> InvalidObjectIdAsync(ServiceFixture fixture, string? acceptLanguage)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/v1/objects/not-a-canonical-uuid");
        if (acceptLanguage is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept-Language", acceptLanguage);
        }

        return fixture.Client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> TransferWithLanguageAsync(
        ServiceFixture fixture,
        Guid objectId,
        Vdo.Register.Abstractions.TransferCommand command,
        string acceptLanguage)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/objects/{objectId:D}/transfers");
        request.Headers.TryAddWithoutValidation("Accept-Language", acceptLanguage);
        request.Headers.Add("Idempotency-Key", command.IdempotencyKey);
        request.Content = new ByteArrayContent(SyntheticJson.Change(command.Event, command.ExpectedPreviousHash));
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return fixture.Client.SendAsync(request);
    }
}
