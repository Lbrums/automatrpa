extern alias CoreHost;

using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AutomatRpa.Core.Identity;
using CoreHost::AutomatRpa.Core.Host.Api;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The whole permission matrix through the API (CA-019.1, CA-018.2 through the same routes): every
/// operation of the OpenAPI document, called by a person holding each role in turn, is refused exactly when the
/// role lacks the operation's <c>x-permission</c> in that environment.</summary>
public sealed partial class UserRoutesTests
{
    [Fact]
    public async Task CA_019_1_every_operation_allows_and_refuses_each_role_as_the_matrix_says()
    {
        await Start();
        var checkedOperations = RunRoutesTests.Operations().Where(o => !o.Permission.StartsWith("none", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(checkedOperations);
        // Every operation of the specification is served (a catch-all {*path} is written {path} there).
        var served = core!.ApiOperations().Select(o => o.Replace("{*", "{", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var unserved = RunRoutesTests.Operations().Select(o => $"{o.Method} {o.Path}").Where(o => !served.Contains(o)).ToList();
        Assert.True(unserved.Count == 0, string.Join('\n', unserved));
        var mismatches = new List<string>();
        foreach (var role in Permissions.ByRole.Keys.Order(StringComparer.Ordinal))
        {
            AddUser("matrix." + role, (role, development, null), (role, production, null));
            var caller = await As("matrix." + role);
            foreach (var (kind, environment) in new[] { ("development", development), ("production", production) })
            {
                RoleGrant[] grant = [new RoleGrant(role, environment, kind, null, kind)];
                var expected = checkedOperations.ToDictionary(o => o, o => OperationPermissions.All[$"{o.Method} {o.Path}".Replace("{path}", "{*path}", StringComparison.Ordinal)].Any(p => Permissions.Allows(grant, p, environment)));
                foreach (var operation in checkedOperations)
                {
                    var status = await Call(caller, operation, kind);
                    var refused = status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound;
                    var ok = expected[operation]
                        ? status is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                        : refused;
                    if (!ok)
                    {
                        mismatches.Add($"{role} {kind} {operation.Method} {operation.Path} ({operation.Permission}, allowed={expected[operation]}): {(int)status}");
                    }
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join('\n', mismatches));
    }

    /// <summary>Calls <paramref name="operation"/> with made-up identifiers and an empty body, in the environment
    /// <paramref name="kind"/>, and answers its status. A stream answers as soon as its headers arrive.</summary>
    private static async Task<HttpStatusCode> Call(Caller caller, RunRoutesTests.Operation operation, string kind)
    {
        var path = Regex.Replace(operation.Path, @"\{(\w+)\}", m => m.Groups[1].Value == "path" ? "main.py" : m.Groups[1].Value == "name" ? "fake-config" : Guid.CreateVersion7().ToString());
        var separator = path.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        using var request = new HttpRequestMessage(new HttpMethod(operation.Method), $"{path.TrimStart('/')}{separator}environment={kind}");
        if (operation.Method is "POST" or "PUT" or "PATCH")
        {
            // Enough to name the target (environment, flow, folder, step), never a valid request: a refusal must come
            // before the content is judged, and an allowed caller then meets a 404 or a 422.
            request.Content = new StringContent(
                $$"""{"environment":"{{kind}}","flowId":"{{Guid.CreateVersion7()}}","folderId":"{{Guid.CreateVersion7()}}","content":"x","flow":{"id":"{{Guid.CreateVersion7()}}"},"version":1,"step":"call","inputs":{ } }""", Encoding.UTF8, "application/json");
            request.Headers.Add(FlowRoutes.IdempotencyHeader, Guid.CreateVersion7().ToString());
        }

        if (operation.Method != "GET")
        {
            request.Headers.Add(PublicApi.CsrfHeader, caller.Csrf);
        }

        if (operation.Method is "PUT" or "PATCH" or "DELETE")
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        }

        using var response = await caller.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }
}
