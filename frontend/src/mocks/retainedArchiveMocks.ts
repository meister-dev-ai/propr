// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// The threads that ProPR retained of backend-service #42 in Acme Corp. The retained archive serves them, and the PR
// view falls back to them because no pull request list of Acme Corp covers the repository.
export const retainedArchiveThreads = [
  {
    threadId: 'thread-pr-1',
    filePath: null,
    line: null,
    status: 'Active',
    updatedAt: new Date(Date.now() - 2 * 3600000).toISOString(),
    comments: [
      {
        commentId: 'comment-pr-1-human',
        authorIdentity: 'jane.developer',
        isAiAuthored: false,
        publishedAt: new Date(Date.now() - 3 * 3600000).toISOString(),
        body: 'Can we double-check the token refresh path before merging?',
      },
    ],
  },
  {
    threadId: 'thread-file-1',
    filePath: 'src/auth/middleware.ts',
    line: 42,
    status: 'Fixed',
    updatedAt: new Date(Date.now() - 90 * 60000).toISOString(),
    comments: [
      {
        commentId: 'comment-file-1-ai',
        authorIdentity: 'ProPR Reviewer',
        isAiAuthored: true,
        publishedAt: new Date(Date.now() - 2 * 3600000).toISOString(),
        body: 'This handler swallows the rejected token error; surface it so callers can react.',
        // Provenance: the review run that produced this AI comment, surfaced as a "View trace" link.
        originatingJobId: '11111111-2222-3333-4444-555555555555',
      },
      {
        commentId: 'comment-file-1-human',
        authorIdentity: 'jane.developer',
        isAiAuthored: false,
        publishedAt: new Date(Date.now() - 100 * 60000).toISOString(),
        body: 'Good catch, fixed by rethrowing with context.',
      },
    ],
  },
]
