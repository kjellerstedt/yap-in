using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using YapIn.Infrastructure.Processes;
using YapIn.Tests.Shared;

namespace YapIn.IntegrationTests.Fakes;

/// <summary>gh's output, shaped as GitHub's GraphQL API sends it, for <see cref="FakeProcessRunner.Respond"/>.</summary>
internal static partial class GitHubResponses
{
    public const string Viewer = "kjellerstedt";

    public const string IdsArgumentPrefix = "ids[]=";

    /// <summary>
    /// Answers the login lookup with <see cref="Viewer"/>, each search with the nodes <paramref name="nodesFor"/>
    /// returns for its query (the text after <c>q=</c>), and each merge state lookup with <c>CLEAN</c> for every id asked for.
    /// A fetch by id, whether the change check or the full fields, gets the nodes <paramref name="pullRequestsById"/> returns
    /// for the ids, by default the latest node a search returned for each; a fetch by address gets the nodes
    /// <paramref name="pullRequestsByUrl"/> returns for the addresses (<c>"null"</c> for one GitHub cannot find). An activity feed
    /// is asked through <paramref name="activity"/> with its path and the ETag sent; by default nothing has changed.
    /// </summary>
    public static Func<ProcessRequest, ProcessResult> Answering(
        Func<string, string[]> nodesFor,
        Func<IReadOnlyList<string>, string[]>? pullRequestsById = null,
        Func<IReadOnlyList<string>, string[]>? pullRequestsByUrl = null,
        Func<string, string?, ProcessResult>? activity = null)
    {
        var searchedNodeById = new Dictionary<string, string>();
        pullRequestsById ??= ids => ids.Where(searchedNodeById.ContainsKey).Select(id => searchedNodeById[id]).ToArray();
        return request => Answer(request, nodesFor, pullRequestsById, pullRequestsByUrl, activity, searchedNodeById);
    }

    private static ProcessResult Answer(
        ProcessRequest request, Func<string, string[]> nodesFor, Func<IReadOnlyList<string>, string[]> pullRequestsById,
        Func<IReadOnlyList<string>, string[]>? pullRequestsByUrl, Func<string, string?, ProcessResult>? activity,
        Dictionary<string, string> searchedNodeById)
    {
        var arguments = request.Arguments;
        if (arguments.Contains("--include"))
        {
            var ifNoneMatch = arguments.FirstOrDefault(argument => argument.StartsWith("If-None-Match: ", StringComparison.Ordinal))?["If-None-Match: ".Length..];
            return (activity ?? ((_, _) => FeedNotModified()))(arguments[arguments.ToList().IndexOf("--include") + 1], ifNoneMatch);
        }
        if (arguments.Contains("user")) return FakeProcessRunner.Succeeds($"{Viewer}\n");
        if (IdsAskedFor(request).Count > 0)
        {
            return FakeProcessRunner.Succeeds(QueryAsks(request, "mergeStateStatus")
                ? MergeStatePage(IdsAskedFor(request))
                : """{"data":{"nodes":[NODES]}}""".Replace("NODES", string.Join(",", pullRequestsById(IdsAskedFor(request))), StringComparison.Ordinal));
        }
        var urls = UrlsAskedFor(request);
        if (urls.Count > 0)
        {
            var nodes = (pullRequestsByUrl ?? (_ => []))(urls);
            return FakeProcessRunner.Succeeds("""{"data":{ALIASES}}""".Replace("ALIASES",
                string.Join(",", nodes.Select((node, index) => $"\"pr{index}\":{node}")), StringComparison.Ordinal));
        }
        var searchQuery = arguments.Single(argument => argument.StartsWith("q=", StringComparison.Ordinal))[2..];
        var searchHits = nodesFor(searchQuery);
        foreach (var node in searchHits)
        {
            if (JsonDocument.Parse(node).RootElement.TryGetProperty("id", out var id)) searchedNodeById[id.GetString()!] = node;
        }
        return FakeProcessRunner.Succeeds(SearchPage(searchHits));
    }

    private static bool QueryAsks(ProcessRequest request, string field) =>
        request.Arguments.Any(argument => argument.StartsWith("query=", StringComparison.Ordinal) && argument.Contains(field, StringComparison.Ordinal));

    /// <summary>The ids of a fetch of every field by id: not the change check, and not a merge state lookup.</summary>
    public static List<string> IdsFetchedInFull(ProcessRequest request) =>
        QueryAsks(request, "latestReviews") ? IdsAskedFor(request) : [];

    public static List<string> IdsOfMergeStateLookup(ProcessRequest request) =>
        QueryAsks(request, "mergeStateStatus") ? IdsAskedFor(request) : [];

    /// <summary>What gh prints with --include for a feed that has a new answer.</summary>
    public static ProcessResult FeedChanged(string entityTag, string body = "[]", int pollInterval = 60) =>
        FakeProcessRunner.Succeeds($"HTTP/2.0 200 OK\r\nEtag: {entityTag}\r\nX-Poll-Interval: {pollInterval}\r\n\r\n{body}");

    /// <summary>What gh prints, and exits 1 with, when GitHub answers 304.</summary>
    public static ProcessResult FeedNotModified() => new(1, "HTTP/2.0 304 Not Modified\r\nX-Poll-Interval: 60\r\n\r\n", "");

    /// <summary>A feed that answers with <paramref name="currentEntityTag"/> and 304 to anyone who already has it, as GitHub does.</summary>
    public static ProcessResult Feed(string currentEntityTag, string? ifNoneMatch, string body = "[]", int pollInterval = 60) =>
        ifNoneMatch == currentEntityTag ? FeedNotModified() : FeedChanged(currentEntityTag, body, pollInterval);

    public static string Notification(string threadId, string updatedAt, string pullRequestUrl)
    {
        var apiUrl = pullRequestUrl.Replace("https://github.com/", "https://api.github.com/repos/", StringComparison.Ordinal)
            .Replace("/pull/", "/pulls/", StringComparison.Ordinal);
        return $$$"""{"id":"{{{threadId}}}","updated_at":"{{{updatedAt}}}","subject":{"type":"PullRequest","url":"{{{apiUrl}}}"}}""";
    }

    /// <summary>The addresses of a fetch by address, which gh is given one <c>urlN=</c> argument per pull request.</summary>
    public static List<string> UrlsAskedFor(ProcessRequest request) =>
        request.Arguments.Where(argument => UrlArgument().IsMatch(argument)).Select(argument => argument[(argument.IndexOf('=', StringComparison.Ordinal) + 1)..]).ToList();

    [GeneratedRegex(@"\Aurl[0-9]+=")]
    private static partial Regex UrlArgument();

    /// <summary>The ids of a lookup by id, which gh is given one <c>ids[]=</c> argument per pull request.</summary>
    public static List<string> IdsAskedFor(ProcessRequest request) =>
        request.Arguments.Where(argument => argument.StartsWith(IdsArgumentPrefix, StringComparison.Ordinal))
            .Select(argument => argument[IdsArgumentPrefix.Length..])
            .ToList();

    private static string MergeStatePage(IEnumerable<string> ids) =>
        """{"data":{"nodes":[NODES]}}""".Replace("NODES",
            string.Join(",", ids.Select(id => $$"""{"id":"{{id}}","mergeStateStatus":"CLEAN"}""")), StringComparison.Ordinal);

    public static string SearchPage(params string[] nodes) =>
        """{"data":{"search":{"pageInfo":{"hasNextPage":false,"endCursor":null},"nodes":[NODES]}}}"""
            .Replace("NODES", string.Join(",", nodes), StringComparison.Ordinal);

    /// <summary>A search hit that is not a pull request, which GitHub sends as an empty object.</summary>
    public const string NotAPullRequest = "{}";

    public static string PullRequest(
        string id, int number, string author = "anna", string reviews = "[]", string? reviewDecision = "REVIEW_REQUIRED",
        string mergeable = "MERGEABLE", bool isDraft = false, string state = "OPEN", string updatedAt = "2026-11-20T09:00:00Z",
        string title = "", string checks = "SUCCESS") => """
        {"id":"__ID__","number":__NUMBER__,"title":"__TITLE__","url":"https://github.com/acme/search/pull/__NUMBER__",
         "isDraft":__DRAFT__,"state":"__STATE__","createdAt":"2026-11-19T08:00:00Z","updatedAt":"__UPDATED__",
         "mergedAt":null,"closedAt":null,"additions":10,"deletions":2,"changedFiles":1,"mergeable":"__MERGEABLE__",
         "reviewDecision":__DECISION__,"headRefName":"feat/x","baseRefName":"main",
         "author":{"login":"__AUTHOR__","avatarUrl":"https://avatars.example/u"},
         "repository":{"nameWithOwner":"acme/search","name":"search","owner":{"login":"acme"},"isPrivate":true},
         "comments":{"totalCount":3,"nodes":[{"author":{"__typename":"Bot","login":"ci"}},{"author":{"__typename":"User","login":"a"}}]},
         "reviewThreads":{"nodes":[{"isResolved":false,"comments":{"totalCount":3,"nodes":[{"author":{"__typename":"User","login":"b"}}]}},
                                   {"isResolved":true,"comments":{"totalCount":2,"nodes":[{"author":{"__typename":"User","login":"codex[bot]"}}]}}]},
         "labels":{"nodes":[{"name":"bug","color":"ff0000"}]},"assignees":{"nodes":[]},
         "reviewRequests":{"nodes":[{"asCodeOwner":true,"requestedReviewer":{"__typename":"Team","slug":"cx"}}]},
         "latestReviews":{"nodes":__REVIEWS__},
         "commits":{"nodes":[{"commit":{"committedDate":"2026-11-20T09:12:39Z","statusCheckRollup":{"state":"__CHECKS__"}}}]},
         "stack":null,"stackEntry":null}
        """
        .Replace("__TITLE__", title.Length > 0 ? title : $"Title {number}", StringComparison.Ordinal)
        .Replace("__UPDATED__", updatedAt, StringComparison.Ordinal)
        .Replace("__ID__", id, StringComparison.Ordinal)
        .Replace("__NUMBER__", number.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("__AUTHOR__", author, StringComparison.Ordinal)
        .Replace("__REVIEWS__", reviews, StringComparison.Ordinal)
        .Replace("__DECISION__", reviewDecision is null ? "null" : $"\"{reviewDecision}\"", StringComparison.Ordinal)
        .Replace("__CHECKS__", checks, StringComparison.Ordinal)
        .Replace("__MERGEABLE__", mergeable, StringComparison.Ordinal)
        .Replace("__DRAFT__", isDraft ? "true" : "false", StringComparison.Ordinal)
        .Replace("__STATE__", state, StringComparison.Ordinal);

    public static string ApprovedBy(string login, string submittedAt) =>
        $$$"""[{"state":"APPROVED","submittedAt":"{{{submittedAt}}}","author":{"login":"{{{login}}}"}}]""";
}
