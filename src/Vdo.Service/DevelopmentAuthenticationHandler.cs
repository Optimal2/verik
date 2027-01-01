// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Vdo.Register.Abstractions;

namespace Vdo.Service;

internal static class DevelopmentAuthenticationDefaults
{
    internal const string Scheme = "VdoDevelopment";
    internal const string Header = "X-Vdo-Development-Key";
    internal const string SyntheticKey = "synthetic-local-development";
}

internal sealed class DevelopmentAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(DevelopmentAuthenticationDefaults.Header, out var values) || values.Count != 1)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var expected = configuration["Development:Key"] ?? DevelopmentAuthenticationDefaults.SyntheticKey;
        var suppliedBytes = Encoding.UTF8.GetBytes(values[0] ?? string.Empty);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        if (!CryptographicOperations.FixedTimeEquals(suppliedBytes, expectedBytes))
        {
            return Task.FromResult(AuthenticateResult.Fail("The synthetic development credential is invalid."));
        }

        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "synthetic-local-developer")],
            DevelopmentAuthenticationDefaults.Scheme);
        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, DevelopmentAuthenticationDefaults.Scheme)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        ApiProblem.WriteAsync(
            Context,
            StatusCodes.Status401Unauthorized,
            RegisterErrorCodes.PolicyDenied,
            "Synthetic development authentication is required.");

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        ApiProblem.WriteAsync(
            Context,
            StatusCodes.Status403Forbidden,
            RegisterErrorCodes.PolicyDenied,
            "The development identity is not authorised for this resource.");
}
