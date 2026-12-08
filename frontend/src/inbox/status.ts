import type { PullRequest } from "./types";

// The order statuses are listed and grouped in. Approved comes after the statuses that still need something.
export const STATUS_ORDER = [
  "Needs your review",
  "Changes requested",
  "Merge conflict",
  "Waiting for review",
  "Draft",
  "Approved after changes requested",
  "Approved",
  "Merged",
  "Closed",
] as const;

export type PullRequestStatus = (typeof STATUS_ORDER)[number];

export const STATUS_TONE: Record<PullRequestStatus, string> = {
  "Needs your review": "var(--accent)",
  "Changes requested": "var(--red)",
  "Merge conflict": "var(--amber)",
  "Waiting for review": "var(--blue)",
  Draft: "var(--muted)",
  Approved: "var(--green)",
  "Approved after changes requested": "var(--green)",
  Merged: "var(--purple)",
  Closed: "var(--muted)",
};

export const STATUS_BADGE_CLASS: Record<PullRequestStatus, string> = {
  "Needs your review": "you",
  "Changes requested": "changes",
  "Merge conflict": "conflict",
  "Waiting for review": "",
  Draft: "draft",
  Approved: "approved",
  "Approved after changes requested": "approved-after-changes",
  Merged: "merged",
  Closed: "draft",
};

export function isPullRequestStatus(value: string): value is PullRequestStatus {
  return (STATUS_ORDER as readonly string[]).includes(value);
}

// The first that applies wins, so a PR's own problems (draft, changes, conflict) come before its review result.
// A conflict wins over an approval that came after changes were requested, because it still blocks merging.
export function status(pr: PullRequest): PullRequestStatus {
  if (pr.state === "MERGED") return "Merged";
  if (pr.state === "CLOSED") return "Closed";
  if (pr.isDraft) return "Draft";
  if (pr.relations.includes("review-you") && pr.myReview === null) return "Needs your review";
  const isApprovedAfterChangesRequested = isApprovedSinceEveryChangesRequested(pr);
  if (pr.reviewDecision === "CHANGES_REQUESTED" && isApprovedAfterChangesRequested === false) return "Changes requested";
  if (pr.mergeable === "CONFLICTING") return "Merge conflict";
  if (pr.reviewDecision === "APPROVED") return "Approved";
  if (isMergeableWithOutdatedApproval(pr)) return "Approved";
  if (isMergeableWithApprovalAndNoReviewDecision(pr)) return "Approved";
  if (isBlockedByUnresolvedThreadsWithApprovalAndNoReviewDecision(pr)) return "Approved";
  if (isApprovedAfterChangesRequested) return "Approved after changes requested";
  return "Waiting for review";
}

// GitHub still asks for a review because the approval predates the newest commits, yet reports the PR as ready to merge
// (the repo lets you through, e.g. an admin bypass). The outdated approval is required so that a PR nobody has
// reviewed, in a repo without a review rule, is not called approved.
function isMergeableWithOutdatedApproval(pr: PullRequest): boolean {
  return pr.reviewDecision === "REVIEW_REQUIRED" && pr.mergeStateStatus === "CLEAN" && staleApprovers(pr).length > 0;
}

// GitHub reports no review decision when the repo's review rule is a ruleset instead of branch protection, so its
// merge state stands in: CLEAN means every rule (code owners, approval of the last push) is met. The approval is
// required so that a PR nobody has reviewed, in a repo without a review rule, is not called approved.
function isMergeableWithApprovalAndNoReviewDecision(pr: PullRequest): boolean {
  return pr.reviewDecision === null && pr.mergeStateStatus === "CLEAN" &&
    pr.reviews.some((review) => review.state === "APPROVED") && changesRequestedReviews(pr).length === 0;
}

// Such a repo may also require every review thread to be resolved, which blocks merging without saying anything about
// the reviews; resolving threads is the author's job, so the PR still counts as approved. GitHub does not say which
// rule blocks, so the others that can be seen must be ruled out: checks have passed, no code owner is still asked to
// review, and an approval is newer than the last commit (a rule may require approval of the last push). A rule that
// cannot be seen (a second approval, a required check that never reported) would be missed.
function isBlockedByUnresolvedThreadsWithApprovalAndNoReviewDecision(pr: PullRequest): boolean {
  const lastCommitAt = pr.lastCommitAt;
  if (lastCommitAt === null) return false;
  return pr.reviewDecision === null && pr.mergeStateStatus === "BLOCKED" && pr.unresolvedReviewThreadCount > 0 &&
    (pr.checks === null || pr.checks === "SUCCESS") && pr.isCodeOwnerReviewRequested === false &&
    pr.reviews.some((review) => review.state === "APPROVED" && review.submittedAt !== null && review.submittedAt > lastCommitAt) &&
    changesRequestedReviews(pr).length === 0;
}

export function changesRequestedReviews(pr: PullRequest): PullRequest["reviews"] {
  return pr.reviews.filter((review) => review.state === "CHANGES_REQUESTED");
}

// GitHub keeps a request for changes in force until its reviewer approves or it is dismissed, even when a later
// review approves. A reviewer saying "lgtm" in a comment does not lift it, so the PR can be ready to merge while GitHub
// still says CHANGES_REQUESTED. Timestamps are GitHub's UTC format, so they compare as text.
function isApprovedSinceEveryChangesRequested(pr: PullRequest): boolean {
  if (pr.reviewDecision !== "CHANGES_REQUESTED") return false;
  const changesRequestedTimes = changesRequestedReviews(pr).map((review) => review.submittedAt);
  // With no visible request for changes, or one without a time, there is nothing to compare an approval against.
  if (changesRequestedTimes.length === 0 || changesRequestedTimes.includes(null)) return false;
  const latestChangesRequestedAt = changesRequestedTimes.reduce((latest, time) => (time! > latest! ? time : latest));
  return pr.reviews.some((review) =>
    review.state === "APPROVED" && review.submittedAt !== null && review.submittedAt > latestChangesRequestedAt!);
}

// Your own PR that nobody has responded to yet, so there is nothing for you to act on. Your own replies don't count as
// feedback; the human comment count includes yours, so a comment from you also ends the wait.
export function isOwnPrAwaitingFeedback(pr: PullRequest, viewer: string): boolean {
  return pr.author === viewer && status(pr) === "Waiting for review" && pr.comments.human === 0 &&
    pr.reviews.every((review) => review.login === viewer);
}

// GitHub keeps listing an approval after new pushes, but a repo may stop counting it (e.g. "approve the latest push").
// It counts as stale when the PR is not approved overall and has commits from after your approval.
export function isMyApprovalStale(pr: PullRequest): boolean {
  return pr.myReview === "APPROVED" && pr.reviewDecision !== "APPROVED" &&
    pr.myReviewAt !== null && pr.lastCommitAt !== null && pr.lastCommitAt > pr.myReviewAt;
}

// Reviewers whose approval came before the newest commit while the PR is not approved overall. Unlike isMyApprovalStale
// this covers every reviewer, so an author sees that the approval they were waiting on has stopped counting.
export function staleApprovers(pr: PullRequest): string[] {
  if (pr.state !== "OPEN" || pr.reviewDecision === "APPROVED" || pr.lastCommitAt === null) return [];
  return pr.reviews
    .filter((review) => review.state === "APPROVED" && review.submittedAt !== null && review.submittedAt < pr.lastCommitAt!)
    .map((review) => review.login);
}
