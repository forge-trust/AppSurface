using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;

// protects: the proof uses the authenticated ticket's validated identity and denies all other outcomes.
// fails_when: claims, missing properties, lookup failures, or inexact app IDs can grant access.
// no_claim: these checks use an in-memory lookup and do not establish PostgreSQL connectivity.
const string issuer = "https://localhost:18443/realms/sample";
const string subject = "fixture-subject";
const string appId = "mixed-resource-app-user";

static AuthenticateResult Ticket(string? issuer, string? subject)
{
    var properties = new AuthenticationProperties();
    if (issuer is not null) properties.Items["supervised.validated-issuer"] = issuer;
    if (subject is not null) properties.Items["supervised.validated-subject"] = subject;
    var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim("iss", "untrusted-issuer"), new Claim("sub", "untrusted-subject")], "fixture"));
    return AuthenticateResult.Success(new AuthenticationTicket(principal, properties, "fixture"));
}

static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException("Failed check: " + name);
}

var calls = 0;
Task<string?> Lookup(string actualIssuer, string actualSubject, CancellationToken token)
{
    calls++;
    Check(actualIssuer == issuer && actualSubject == subject, "validated ticket values");
    Check(token.CanBeCanceled, "bounded lookup");
    return Task.FromResult<string?>(appId);
}

Check(await MixedResourceSubjectProof.MatchesAsync(Ticket(issuer, subject), Lookup, default), "valid mapping");
foreach (var ticket in new[] { AuthenticateResult.NoResult(), AuthenticateResult.Fail("fixture"),
             Ticket(null, subject), Ticket(issuer, null), Ticket(" ", subject), Ticket(issuer, " ") })
    Check(!await MixedResourceSubjectProof.MatchesAsync(ticket, Lookup, default), "invalid ticket");
Check(calls == 1, "invalid tickets never query");

foreach (var value in new string?[] { null, "", "MIXED-RESOURCE-APP-USER", appId + " " })
    Check(!await MixedResourceSubjectProof.MatchesAsync(Ticket(issuer, subject),
        (_, _, _) => Task.FromResult(value), default), "inexact mapping");

Check(!await MixedResourceSubjectProof.MatchesAsync(Ticket(issuer, subject),
    (_, _, _) => throw new InvalidOperationException(), default), "lookup failure");
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
Check(!await MixedResourceSubjectProof.MatchesAsync(Ticket(issuer, subject), Lookup, cancelled.Token), "cancelled request");
Check(calls == 1, "cancelled request never queries");
using var cancelledDuringLookup = new CancellationTokenSource();
Check(!await MixedResourceSubjectProof.MatchesAsync(Ticket(issuer, subject), (_, _, _) =>
{
    cancelledDuringLookup.Cancel();
    return Task.FromResult<string?>(appId);
}, cancelledDuringLookup.Token), "cancelled lookup");

Console.WriteLine("Mixed web proof checks passed.");
