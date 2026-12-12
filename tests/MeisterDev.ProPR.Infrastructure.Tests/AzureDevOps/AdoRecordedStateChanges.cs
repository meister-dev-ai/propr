// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

/// <summary>
///     Answers of the Azure DevOps REST API 7.1 to abandoning and reactivating a pull request, recorded against a real
///     organization and scrubbed: the organization, project and repository names, the people, the identities, the
///     descriptors and the commit ids are placeholders.
/// </summary>
internal static class AdoRecordedStateChanges
{
    /// <summary>The answer of Azure DevOps to the status <c>abandoned</c>: the status <c>abandoned</c> with a closing date.</summary>
    internal const string Abandoned =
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
          "pullRequestId": 915,
          "codeReviewId": 915,
          "status": "abandoned",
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
          "creationDate": "2026-12-07T03:30:17.8413009Z",
          "closedDate": "2026-12-07T03:30:27.5459545Z",
          "title": "ProPR recorded check 20261207032955 b",
          "description": "Throwaway pull request of a recorded check.",
          "sourceRefName": "refs/heads/propr-check/20261207032955-b",
          "targetRefName": "refs/heads/main",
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
          "reviewers": [],
          "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/915",
          "_links": {
            "self": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/915"
            },
            "repository": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001"
            },
            "workItems": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/915/workitems"
            },
            "sourceBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/propr-check/20261207032955-b"
            },
            "targetBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/main"
            },
            "statuses": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/915/statuses"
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
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/915/iterations"
            }
          },
          "supportsIterations": true,
          "artifactId": "vstfs:///Git/PullRequestId/00000000-0000-4000-8000-000000000002%2f00000000-0000-4000-8000-000000000001%2f915"
        }
        """;

    /// <summary>
    ///     The answer of Azure DevOps to the status <c>active</c> on an abandoned pull request: the status <c>active</c> without
    ///     a closing date and with the merge status <c>queued</c>, because Azure DevOps computes the merge again.
    /// </summary>
    internal const string Reactivated =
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
          "pullRequestId": 915,
          "codeReviewId": 915,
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
          "creationDate": "2026-12-07T03:30:17.8413009Z",
          "title": "ProPR recorded check 20261207032955 b",
          "description": "Throwaway pull request of a recorded check.",
          "sourceRefName": "refs/heads/propr-check/20261207032955-b",
          "targetRefName": "refs/heads/main",
          "mergeStatus": "queued",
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
          "reviewers": [],
          "url": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/915",
          "_links": {
            "self": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/915"
            },
            "repository": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001"
            },
            "workItems": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/915/workitems"
            },
            "sourceBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/propr-check/20261207032955-b"
            },
            "targetBranch": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/refs/heads/main"
            },
            "statuses": {
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/915/statuses"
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
              "href": "https://dev.azure.com/fabrikam/00000000-0000-4000-8000-000000000002/_apis/git/repositories/00000000-0000-4000-8000-000000000001/pullRequests/915/iterations"
            }
          },
          "supportsIterations": true,
          "artifactId": "vstfs:///Git/PullRequestId/00000000-0000-4000-8000-000000000002%2f00000000-0000-4000-8000-000000000001%2f915"
        }
        """;
}
