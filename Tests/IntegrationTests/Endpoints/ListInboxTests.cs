using YapIn.Api.Responses;
using YapIn.IntegrationTests.Fakes;
using YapIn.Tests.Shared;
using static YapIn.IntegrationTests.Assertions;

namespace YapIn.IntegrationTests.Endpoints;

public sealed class ListInboxTests
{
    [Fact]
    public async Task Combines_each_relation_search_into_one_inbox()
    {
        // Arrange
        await using var fixture = new Fixture();
        var myApproval = GitHubResponses.ApprovedBy(GitHubResponses.Viewer, "2026-11-20T08:01:49Z");
        fixture.Programs.Respond = GitHubResponses.Answering(searchQuery => searchQuery switch
        {
            _ when searchQuery.Contains("is:open", StringComparison.Ordinal) == false => [GitHubResponses.NotAPullRequest],
            _ when searchQuery.EndsWith(" author:@me", StringComparison.Ordinal) => [GitHubResponses.PullRequest("A", 1)],
            _ when searchQuery.EndsWith(" involves:@me", StringComparison.Ordinal) =>
                [GitHubResponses.PullRequest("A", 1), GitHubResponses.PullRequest("B", 2, reviews: myApproval), GitHubResponses.NotAPullRequest],
            _ => [],
        });

        // Act
        var result = await fixture.Driver.ListInboxAsync(state: "open");

        // Assert
        var inbox = AssertOk<InboxResponse>(result);
        Assert.Equal(GitHubResponses.Viewer, inbox.Viewer);
        var prs = inbox.Prs.ToDictionary(pr => pr.Id);
        Assert.Equal(["A", "B"], prs.Keys.Order());
        Assert.Equal(["authored"], prs["A"].Relations);
        Assert.Equal(["involved"], prs["B"].Relations);

        var approved = prs["B"];
        Assert.Equal("APPROVED", approved.MyReview);
        Assert.Equal("2026-11-20T08:01:49Z", approved.MyReviewAt);
        // Every reviewer's latest review reaches the page, which compares their times to tell an approval after a request for changes.
        Assert.Equal([new ReviewResponse(GitHubResponses.Viewer, "APPROVED", "2026-11-20T08:01:49Z")], approved.Reviews);
        Assert.Equal("2026-11-20T09:12:39Z", approved.LastCommitAt);
        Assert.Equal("2026-11-20T09:00:00Z", approved.UpdatedAt);
        Assert.Equal("acme/search", approved.Repo);
        Assert.Equal("acme", approved.Owner);
        // Conversation comments (2 human, 1 bot) plus inline review threads, counted by who opened each (3 human, 2 bot).
        Assert.Equal(new CommentCountsResponse(Human: 5, Bot: 3), approved.Comments);
        Assert.Equal(["team:cx"], approved.ReviewRequests);
        Assert.True(approved.IsCodeOwnerReviewRequested);
        Assert.Equal(1, approved.UnresolvedReviewThreadCount);
        Assert.Equal("SUCCESS", approved.Checks);
        Assert.Null(prs["A"].MyReview);
    }

    [Fact]
    public async Task Open_view_also_searches_pull_requests_merged_in_the_last_12_hours()
    {
        // Arrange
        await using var fixture = new Fixture();
        fixture.Programs.Respond = GitHubResponses.Answering(_ => []);

        // Act
        await fixture.Driver.ListInboxAsync(state: "open");

        // Assert
        var searchQueries = SearchQueries(fixture);
        Assert.Equal(14, searchQueries.Count);
        Assert.Equal(7, searchQueries.Count(query => query.Contains(" is:open ", StringComparison.Ordinal)));
        Assert.Equal(7, searchQueries.Count(query => query.Contains(" is:merged merged:>=2026-11-20T00:00:00Z ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("merged", "30", "is:merged merged:>=2026-10-21")]
    [InlineData("closed", "7", "is:closed closed:>=2026-11-13")]
    public async Task Merged_and_closed_views_search_back_the_chosen_number_of_days(string state, string days, string expectedScope)
    {
        // Arrange
        await using var fixture = new Fixture();
        fixture.Programs.Respond = GitHubResponses.Answering(_ => []);

        // Act
        await fixture.Driver.ListInboxAsync(state, days);

        // Assert
        Assert.All(SearchQueries(fixture), query => Assert.Contains($" {expectedScope} ", query, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("anything", "99999")]
    [InlineData(null, "0")]
    [InlineData("OPEN", "-1")]
    public async Task Falls_back_to_the_open_view_for_values_it_does_not_know(string? state, string? days)
    {
        // Arrange
        await using var fixture = new Fixture();
        fixture.Programs.Respond = GitHubResponses.Answering(_ => []);

        // Act
        var result = await fixture.Driver.ListInboxAsync(state, days);

        // Assert
        AssertOk<InboxResponse>(result);
        Assert.Contains(SearchQueries(fixture), query => query.Contains(" is:open ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Serves_the_cached_inbox_until_asked_to_rebuild()
    {
        // Arrange
        await using var fixture = new Fixture();
        fixture.Programs.Respond = GitHubResponses.Answering(_ => []);
        await fixture.Driver.ListInboxAsync();
        var searchesAfterFirstLoad = SearchQueries(fixture).Count;

        // Act
        await fixture.Driver.ListInboxAsync();
        var searchesAfterCachedLoad = SearchQueries(fixture).Count;
        await fixture.Driver.ListInboxAsync(rebuild: true);

        // Assert
        Assert.Equal(searchesAfterFirstLoad, searchesAfterCachedLoad);
        Assert.Equal(2 * searchesAfterFirstLoad, SearchQueries(fixture).Count);
    }

    [Fact]
    public async Task Rebuilding_fetches_in_full_only_pull_requests_that_are_new_or_changed_and_takes_relations_from_the_new_searches()
    {
        // Arrange
        await using var fixture = new Fixture();
        var isRebuild = false;
        fixture.Programs.Respond = GitHubResponses.Answering(searchQuery => searchQuery switch
        {
            _ when searchQuery.Contains("is:open", StringComparison.Ordinal) == false => [],
            _ when searchQuery.EndsWith(" author:@me", StringComparison.Ordinal) && isRebuild =>
            [
                GitHubResponses.PullRequest("UNCHANGED", 1),
                GitHubResponses.PullRequest("UPDATED", 2, updatedAt: "2026-11-20T11:00:00Z", title: "New title"),
                // A conflict leaves updatedAt alone, so the change check asks for mergeable too.
                GitHubResponses.PullRequest("NOW_CONFLICTING", 3, mergeable: "CONFLICTING"),
                GitHubResponses.PullRequest("NEW", 4),
            ],
            _ when searchQuery.EndsWith(" author:@me", StringComparison.Ordinal) =>
                [GitHubResponses.PullRequest("UNCHANGED", 1), GitHubResponses.PullRequest("UPDATED", 2), GitHubResponses.PullRequest("NOW_CONFLICTING", 3)],
            _ when searchQuery.EndsWith(" assignee:@me", StringComparison.Ordinal) && isRebuild => [GitHubResponses.PullRequest("UNCHANGED", 1)],
            _ => [],
        });
        await fixture.Driver.ListInboxAsync(state: "open");
        var fetchesBefore = FetchedInFullIds(fixture).Count;

        // Act
        isRebuild = true;
        var result = await fixture.Driver.ListInboxAsync(state: "open", rebuild: true);

        // Assert
        Assert.Equal(["NEW", "NOW_CONFLICTING", "UPDATED"], FetchedInFullIds(fixture).Skip(fetchesBefore).Order());
        var prs = AssertOk<InboxResponse>(result).Prs.ToDictionary(pr => pr.Id);
        Assert.Equal(["NEW", "NOW_CONFLICTING", "UNCHANGED", "UPDATED"], prs.Keys.Order());
        Assert.Equal(["authored", "assigned"], prs["UNCHANGED"].Relations);
        Assert.Equal("New title", prs["UPDATED"].Title);
        Assert.Equal("CONFLICTING", prs["NOW_CONFLICTING"].Mergeable);
    }

    [Fact]
    public async Task Tells_the_page_a_fixed_message_when_gh_fails_and_keeps_gh_output_out_of_it()
    {
        // Arrange
        await using var fixture = new Fixture();
        fixture.Programs.Respond = _ => FakeProcessRunner.Fails("HTTP 401: token ghp_secret is invalid");

        // Act
        var result = await fixture.Driver.ListInboxAsync();

        // Assert
        var error = AssertError(result, 502);
        Assert.DoesNotContain("ghp_secret", error, StringComparison.Ordinal);
        Assert.Contains("Is gh signed in?", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Looks_up_merge_state_only_for_open_pull_requests_that_merge_state_could_show_as_approved()
    {
        // Arrange
        await using var fixture = new Fixture();
        var approval = GitHubResponses.ApprovedBy("pelto", "2026-11-20T08:01:49Z");
        fixture.Programs.Respond = GitHubResponses.Answering(searchQuery => searchQuery switch
        {
            _ when searchQuery.Contains("is:open", StringComparison.Ordinal) == false => [],
            _ when searchQuery.EndsWith(" author:@me", StringComparison.Ordinal) =>
            [
                GitHubResponses.PullRequest("CANDIDATE", 1, reviews: approval),
                GitHubResponses.PullRequest("NO_REVIEW_DECISION", 6, reviews: approval, reviewDecision: null),
                GitHubResponses.PullRequest("NO_REVIEW_DECISION_CHECKS_FAILING", 7, reviews: approval, reviewDecision: null, checks: "FAILURE"),
                GitHubResponses.PullRequest("NO_REVIEW_DECISION_NOT_REVIEWED", 8, reviewDecision: null),
                GitHubResponses.PullRequest("NOT_REVIEWED", 2),
                GitHubResponses.PullRequest("ALREADY_APPROVED", 3, reviews: approval, reviewDecision: "APPROVED"),
                GitHubResponses.PullRequest("DRAFT", 4, reviews: approval, isDraft: true),
                GitHubResponses.PullRequest("CONFLICTING", 5, reviews: approval, mergeable: "CONFLICTING"),
            ],
            _ => [],
        });

        // Act
        var result = await fixture.Driver.ListInboxAsync(state: "open");

        // Assert
        string[] lookedUpIds = ["CANDIDATE", "NO_REVIEW_DECISION"];
        Assert.Equal(lookedUpIds, MergeStateLookupIds(fixture).Order());
        var mergeStateStatusById = AssertOk<InboxResponse>(result).Prs.ToDictionary(pr => pr.Id, pr => pr.MergeStateStatus);
        Assert.All(lookedUpIds, id => Assert.Equal("CLEAN", mergeStateStatusById[id]));
        Assert.All(mergeStateStatusById.Where(entry => lookedUpIds.Contains(entry.Key) == false), entry => Assert.Equal("UNKNOWN", entry.Value));
    }

    [Fact]
    public async Task Looks_up_merge_state_ten_pull_requests_at_a_time_and_not_at_all_when_none_could_need_it()
    {
        // Arrange
        await using var fixture = new Fixture();
        var approval = GitHubResponses.ApprovedBy("pelto", "2026-11-20T08:01:49Z");
        var searchHits = Enumerable.Range(1, 25).Select(number => GitHubResponses.PullRequest($"PR{number}", number, reviews: approval)).ToArray();
        fixture.Programs.Respond = GitHubResponses.Answering(searchQuery =>
            searchQuery.Contains("is:open", StringComparison.Ordinal) && searchQuery.EndsWith(" author:@me", StringComparison.Ordinal) ? searchHits : []);

        // Act
        await fixture.Driver.ListInboxAsync(state: "open");

        // Assert
        var lookups = fixture.Programs.RequestsTo("gh").Select(GitHubResponses.IdsOfMergeStateLookup).Where(ids => ids.Count > 0).ToList();
        Assert.Equal([5, 10, 10], lookups.Select(ids => ids.Count).Order());
        Assert.Equal(25, lookups.SelectMany(ids => ids).Distinct().Count());
    }

    [Fact]
    public async Task Does_not_ask_for_merge_state_when_no_pull_request_could_need_it()
    {
        // Arrange
        await using var fixture = new Fixture();
        fixture.Programs.Respond = GitHubResponses.Answering(searchQuery =>
            searchQuery.Contains("is:open", StringComparison.Ordinal) ? [GitHubResponses.PullRequest("A", 1)] : []);

        // Act
        await fixture.Driver.ListInboxAsync(state: "open");

        // Assert
        Assert.Empty(MergeStateLookupIds(fixture));
        Assert.DoesNotContain(fixture.Programs.RequestsTo("gh").SelectMany(request => request.Arguments),
            argument => argument.Contains("mergeStateStatus", StringComparison.Ordinal) && argument.Contains("search(", StringComparison.Ordinal));
    }

    private static List<string> FetchedInFullIds(Fixture fixture) =>
        fixture.Programs.RequestsTo("gh").SelectMany(GitHubResponses.IdsFetchedInFull).ToList();

    private static List<string> MergeStateLookupIds(Fixture fixture) =>
        fixture.Programs.RequestsTo("gh").SelectMany(GitHubResponses.IdsOfMergeStateLookup).ToList();

    private static List<string> SearchQueries(Fixture fixture) =>
        fixture.Programs.RequestsTo("gh")
            .SelectMany(request => request.Arguments)
            .Where(argument => argument.StartsWith("q=", StringComparison.Ordinal))
            .Select(argument => argument[2..] + " ")
            .ToList();
}
