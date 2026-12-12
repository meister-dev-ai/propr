// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

/// <summary>
///     Answers of the Azure DevOps REST API 7.1 to switching a pull request to a draft and back, recorded against a real
///     organization and scrubbed: the organization, project and repository names, the people, the identities, the
///     descriptors and the commit ids are placeholders.
/// </summary>
internal static class AdoRecordedDraftChanges
{
    /// <summary>The answer of Azure DevOps to <c>isDraft</c> true: the pull request as a draft, with the vote 10 of the reviewer that the answer still shows.</summary>
    internal const string Drafted =
        """
        {
          "repository": {
            "id": "00000000-0000-4000-8000-000000000001",
            "name": "example",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001",
            "project": {
              "id": "00000000-0000-4000-8000-000000000002",
              "name": "example",
              "url": "https://dev.azure.com/fabrikam/_apis/projects/00000000-0000-4000-8000-000000000002",
              "state": "wellFormed",
              "revision": 37,
              "visibility": "private",
              "lastUpdateTime": "2026-08-04T03:04:30.367Z"
            },
            "size": 242,
            "remoteUrl": "https://fabrikam@dev.azure.com/fabrikam/example/_git/example",
            "sshUrl": "git@ssh.dev.azure.com:v3/fabrikam/example/example",
            "webUrl": "https://dev.azure.com/fabrikam/example/_git/example",
            "isDisabled": false,
            "isInMaintenance": false
          },
          "pullRequestId": 914,
          "codeReviewId": 914,
          "status": "active",
          "createdBy": {
            "displayName": "Example User",
            "url": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004",
            "_links": {
              "avatar": {
                "href": "https://dev.azure.com/fabrikam/_apis/GraphProfile/MemberAvatars/aad.ZXhhbXBsZS11c2Vy"
              }
            },
            "id": "00000000-0000-4000-8000-000000000004",
            "uniqueName": "user@example.com",
            "imageUrl": "https://dev.azure.com/fabrikam/_api/_common/identityImage?id=00000000-0000-4000-8000-000000000004",
            "descriptor": "aad.ZXhhbXBsZS11c2Vy"
          },
          "creationDate": "2026-12-07T03:29:58.4481897Z",
          "title": "ProPR recorded check 20261207032955 a",
          "description": "Throwaway pull request of a recorded check.",
          "sourceRefName": "refs/heads/propr-check/20261207032955-a",
          "targetRefName": "refs/heads/main",
          "mergeStatus": "succeeded",
          "isDraft": true,
          "mergeId": "00000000-0000-4000-8000-000000000005",
          "lastMergeSourceCommit": {
            "commitId": "1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
          },
          "lastMergeTargetCommit": {
            "commitId": "2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
          },
          "lastMergeCommit": {
            "commitId": "3ccccccccccccccccccccccccccccccccccccccc",
            "author": {
              "name": "Example User",
              "email": "user@example.com",
              "date": "2026-12-07T03:29:58Z"
            },
            "committer": {
              "name": "Example User",
              "email": "user@example.com",
              "date": "2026-12-07T03:29:58Z"
            },
            "comment": "Merge pull request 914 from propr-check/20261207032955-a into main",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/3ccccccccccccccccccccccccccccccccccccccc"
          },
          "reviewers": [
            {
              "reviewerUrl": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/reviewers/00000000-0000-4000-8000-000000000004",
              "vote": 10,
              "hasDeclined": false,
              "isFlagged": false,
              "displayName": "Example User",
              "url": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004",
              "_links": {
                "avatar": {
                  "href": "https://dev.azure.com/fabrikam/_apis/GraphProfile/MemberAvatars/aad.ZXhhbXBsZS11c2Vy"
                }
              },
              "id": "00000000-0000-4000-8000-000000000004",
              "uniqueName": "user@example.com",
              "imageUrl": "https://dev.azure.com/fabrikam/_api/_common/identityImage?id=00000000-0000-4000-8000-000000000004"
            }
          ],
          "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914",
          "_links": {
            "self": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914"
            },
            "repository": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001"
            },
            "workItems": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/workitems"
            },
            "sourceBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/propr-check/20261207032955-a"
            },
            "targetBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/main"
            },
            "statuses": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/statuses"
            },
            "sourceCommit": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            },
            "targetCommit": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
            },
            "createdBy": {
              "href": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004"
            },
            "iterations": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/iterations"
            }
          },
          "supportsIterations": true,
          "artifactId": "vstfs:///Git/PullRequestId/00000000-0000-4000-8000-000000000002%2f00000000-0000-4000-8000-000000000001%2f914"
        }
        """;

    /// <summary>The pull request as Azure DevOps returned it right after the switch to a draft: a draft whose reviewer has the vote 0.</summary>
    internal const string ReadAfterDraft =
        """
        {
          "repository": {
            "id": "00000000-0000-4000-8000-000000000001",
            "name": "example",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001",
            "project": {
              "id": "00000000-0000-4000-8000-000000000002",
              "name": "example",
              "url": "https://dev.azure.com/fabrikam/_apis/projects/00000000-0000-4000-8000-000000000002",
              "state": "wellFormed",
              "revision": 37,
              "visibility": "private",
              "lastUpdateTime": "2026-08-04T03:04:30.367Z"
            },
            "size": 242,
            "remoteUrl": "https://fabrikam@dev.azure.com/fabrikam/example/_git/example",
            "sshUrl": "git@ssh.dev.azure.com:v3/fabrikam/example/example",
            "webUrl": "https://dev.azure.com/fabrikam/example/_git/example",
            "isDisabled": false,
            "isInMaintenance": false
          },
          "pullRequestId": 914,
          "codeReviewId": 914,
          "status": "active",
          "createdBy": {
            "displayName": "Example User",
            "url": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004",
            "_links": {
              "avatar": {
                "href": "https://dev.azure.com/fabrikam/_apis/GraphProfile/MemberAvatars/aad.ZXhhbXBsZS11c2Vy"
              }
            },
            "id": "00000000-0000-4000-8000-000000000004",
            "uniqueName": "user@example.com",
            "imageUrl": "https://dev.azure.com/fabrikam/_api/_common/identityImage?id=00000000-0000-4000-8000-000000000004",
            "descriptor": "aad.ZXhhbXBsZS11c2Vy"
          },
          "creationDate": "2026-12-07T03:29:58.4481897Z",
          "title": "ProPR recorded check 20261207032955 a",
          "description": "Throwaway pull request of a recorded check.",
          "sourceRefName": "refs/heads/propr-check/20261207032955-a",
          "targetRefName": "refs/heads/main",
          "mergeStatus": "succeeded",
          "isDraft": true,
          "mergeId": "00000000-0000-4000-8000-000000000005",
          "lastMergeSourceCommit": {
            "commitId": "1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
          },
          "lastMergeTargetCommit": {
            "commitId": "2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
          },
          "lastMergeCommit": {
            "commitId": "3ccccccccccccccccccccccccccccccccccccccc",
            "author": {
              "name": "Example User",
              "email": "user@example.com",
              "date": "2026-12-07T03:29:58Z"
            },
            "committer": {
              "name": "Example User",
              "email": "user@example.com",
              "date": "2026-12-07T03:29:58Z"
            },
            "comment": "Merge pull request 914 from propr-check/20261207032955-a into main",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/3ccccccccccccccccccccccccccccccccccccccc"
          },
          "reviewers": [
            {
              "reviewerUrl": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/reviewers/00000000-0000-4000-8000-000000000004",
              "vote": 0,
              "hasDeclined": false,
              "isFlagged": false,
              "displayName": "Example User",
              "url": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004",
              "_links": {
                "avatar": {
                  "href": "https://dev.azure.com/fabrikam/_apis/GraphProfile/MemberAvatars/aad.ZXhhbXBsZS11c2Vy"
                }
              },
              "id": "00000000-0000-4000-8000-000000000004",
              "uniqueName": "user@example.com",
              "imageUrl": "https://dev.azure.com/fabrikam/_api/_common/identityImage?id=00000000-0000-4000-8000-000000000004"
            }
          ],
          "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914",
          "_links": {
            "self": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914"
            },
            "repository": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001"
            },
            "workItems": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/workitems"
            },
            "sourceBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/propr-check/20261207032955-a"
            },
            "targetBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/main"
            },
            "statuses": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/statuses"
            },
            "sourceCommit": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            },
            "targetCommit": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
            },
            "createdBy": {
              "href": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004"
            },
            "iterations": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/iterations"
            }
          },
          "supportsIterations": true,
          "artifactId": "vstfs:///Git/PullRequestId/00000000-0000-4000-8000-000000000002%2f00000000-0000-4000-8000-000000000001%2f914"
        }
        """;

    /// <summary>The answer of Azure DevOps to <c>isDraft</c> false: the pull request as an active pull request that is not a draft.</summary>
    internal const string Published =
        """
        {
          "repository": {
            "id": "00000000-0000-4000-8000-000000000001",
            "name": "example",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001",
            "project": {
              "id": "00000000-0000-4000-8000-000000000002",
              "name": "example",
              "url": "https://dev.azure.com/fabrikam/_apis/projects/00000000-0000-4000-8000-000000000002",
              "state": "wellFormed",
              "revision": 37,
              "visibility": "private",
              "lastUpdateTime": "2026-08-04T03:04:30.367Z"
            },
            "size": 242,
            "remoteUrl": "https://fabrikam@dev.azure.com/fabrikam/example/_git/example",
            "sshUrl": "git@ssh.dev.azure.com:v3/fabrikam/example/example",
            "webUrl": "https://dev.azure.com/fabrikam/example/_git/example",
            "isDisabled": false,
            "isInMaintenance": false
          },
          "pullRequestId": 914,
          "codeReviewId": 914,
          "status": "active",
          "createdBy": {
            "displayName": "Example User",
            "url": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004",
            "_links": {
              "avatar": {
                "href": "https://dev.azure.com/fabrikam/_apis/GraphProfile/MemberAvatars/aad.ZXhhbXBsZS11c2Vy"
              }
            },
            "id": "00000000-0000-4000-8000-000000000004",
            "uniqueName": "user@example.com",
            "imageUrl": "https://dev.azure.com/fabrikam/_api/_common/identityImage?id=00000000-0000-4000-8000-000000000004",
            "descriptor": "aad.ZXhhbXBsZS11c2Vy"
          },
          "creationDate": "2026-12-07T03:29:58.4481897Z",
          "title": "ProPR recorded check 20261207032955 a",
          "description": "Throwaway pull request of a recorded check.",
          "sourceRefName": "refs/heads/propr-check/20261207032955-a",
          "targetRefName": "refs/heads/main",
          "mergeStatus": "succeeded",
          "isDraft": false,
          "mergeId": "00000000-0000-4000-8000-000000000005",
          "lastMergeSourceCommit": {
            "commitId": "1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
          },
          "lastMergeTargetCommit": {
            "commitId": "2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
          },
          "lastMergeCommit": {
            "commitId": "3ccccccccccccccccccccccccccccccccccccccc",
            "author": {
              "name": "Example User",
              "email": "user@example.com",
              "date": "2026-12-07T03:29:58Z"
            },
            "committer": {
              "name": "Example User",
              "email": "user@example.com",
              "date": "2026-12-07T03:29:58Z"
            },
            "comment": "Merge pull request 914 from propr-check/20261207032955-a into main",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/3ccccccccccccccccccccccccccccccccccccccc"
          },
          "reviewers": [
            {
              "reviewerUrl": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/reviewers/00000000-0000-4000-8000-000000000004",
              "vote": 0,
              "hasDeclined": false,
              "isFlagged": false,
              "displayName": "Example User",
              "url": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004",
              "_links": {
                "avatar": {
                  "href": "https://dev.azure.com/fabrikam/_apis/GraphProfile/MemberAvatars/aad.ZXhhbXBsZS11c2Vy"
                }
              },
              "id": "00000000-0000-4000-8000-000000000004",
              "uniqueName": "user@example.com",
              "imageUrl": "https://dev.azure.com/fabrikam/_api/_common/identityImage?id=00000000-0000-4000-8000-000000000004"
            }
          ],
          "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914",
          "_links": {
            "self": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914"
            },
            "repository": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001"
            },
            "workItems": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/workitems"
            },
            "sourceBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/propr-check/20261207032955-a"
            },
            "targetBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/main"
            },
            "statuses": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/statuses"
            },
            "sourceCommit": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            },
            "targetCommit": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
            },
            "createdBy": {
              "href": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004"
            },
            "iterations": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/iterations"
            }
          },
          "supportsIterations": true,
          "artifactId": "vstfs:///Git/PullRequestId/00000000-0000-4000-8000-000000000002%2f00000000-0000-4000-8000-000000000001%2f914"
        }
        """;

    /// <summary>The pull request as Azure DevOps returned it right after the publishing: an active pull request that is not a draft.</summary>
    internal const string ReadAfterPublishing =
        """
        {
          "repository": {
            "id": "00000000-0000-4000-8000-000000000001",
            "name": "example",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001",
            "project": {
              "id": "00000000-0000-4000-8000-000000000002",
              "name": "example",
              "url": "https://dev.azure.com/fabrikam/_apis/projects/00000000-0000-4000-8000-000000000002",
              "state": "wellFormed",
              "revision": 37,
              "visibility": "private",
              "lastUpdateTime": "2026-08-04T03:04:30.367Z"
            },
            "size": 242,
            "remoteUrl": "https://fabrikam@dev.azure.com/fabrikam/example/_git/example",
            "sshUrl": "git@ssh.dev.azure.com:v3/fabrikam/example/example",
            "webUrl": "https://dev.azure.com/fabrikam/example/_git/example",
            "isDisabled": false,
            "isInMaintenance": false
          },
          "pullRequestId": 914,
          "codeReviewId": 914,
          "status": "active",
          "createdBy": {
            "displayName": "Example User",
            "url": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004",
            "_links": {
              "avatar": {
                "href": "https://dev.azure.com/fabrikam/_apis/GraphProfile/MemberAvatars/aad.ZXhhbXBsZS11c2Vy"
              }
            },
            "id": "00000000-0000-4000-8000-000000000004",
            "uniqueName": "user@example.com",
            "imageUrl": "https://dev.azure.com/fabrikam/_api/_common/identityImage?id=00000000-0000-4000-8000-000000000004",
            "descriptor": "aad.ZXhhbXBsZS11c2Vy"
          },
          "creationDate": "2026-12-07T03:29:58.4481897Z",
          "title": "ProPR recorded check 20261207032955 a",
          "description": "Throwaway pull request of a recorded check.",
          "sourceRefName": "refs/heads/propr-check/20261207032955-a",
          "targetRefName": "refs/heads/main",
          "mergeStatus": "succeeded",
          "isDraft": false,
          "mergeId": "00000000-0000-4000-8000-000000000005",
          "lastMergeSourceCommit": {
            "commitId": "1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
          },
          "lastMergeTargetCommit": {
            "commitId": "2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
          },
          "lastMergeCommit": {
            "commitId": "3ccccccccccccccccccccccccccccccccccccccc",
            "author": {
              "name": "Example User",
              "email": "user@example.com",
              "date": "2026-12-07T03:29:58Z"
            },
            "committer": {
              "name": "Example User",
              "email": "user@example.com",
              "date": "2026-12-07T03:29:58Z"
            },
            "comment": "Merge pull request 914 from propr-check/20261207032955-a into main",
            "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/3ccccccccccccccccccccccccccccccccccccccc"
          },
          "reviewers": [
            {
              "reviewerUrl": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/reviewers/00000000-0000-4000-8000-000000000004",
              "vote": 0,
              "hasDeclined": false,
              "isFlagged": false,
              "displayName": "Example User",
              "url": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004",
              "_links": {
                "avatar": {
                  "href": "https://dev.azure.com/fabrikam/_apis/GraphProfile/MemberAvatars/aad.ZXhhbXBsZS11c2Vy"
                }
              },
              "id": "00000000-0000-4000-8000-000000000004",
              "uniqueName": "user@example.com",
              "imageUrl": "https://dev.azure.com/fabrikam/_api/_common/identityImage?id=00000000-0000-4000-8000-000000000004"
            }
          ],
          "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914",
          "_links": {
            "self": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914"
            },
            "repository": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001"
            },
            "workItems": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/workitems"
            },
            "sourceBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/propr-check/20261207032955-a"
            },
            "targetBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/main"
            },
            "statuses": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/statuses"
            },
            "sourceCommit": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            },
            "targetCommit": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/commits/2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
            },
            "createdBy": {
              "href": "https://vssps.example.com/A00000000-0000-4000-8000-000000000003/_apis/Identities/00000000-0000-4000-8000-000000000004"
            },
            "iterations": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/914/iterations"
            }
          },
          "supportsIterations": true,
          "artifactId": "vstfs:///Git/PullRequestId/00000000-0000-4000-8000-000000000002%2f00000000-0000-4000-8000-000000000001%2f914"
        }
        """;
}
