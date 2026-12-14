# How to contribute

Great you are here! We welcome contributions from the community to help us build and improve ProPR. Here are some ways you can get involved:

- **Report issues**: If you find a bug or have a feature request, please open an issue on GitHub. We use issues to track bugs, plan features, and organize our work.
- **Submit pull requests**: If you want to contribute code, please fork the repository and submit a pull request. We welcome contributions of all sizes, from small bug fixes to large features. Please make sure to follow our coding standards and include tests for your changes.

### Developer Certificate of Origin (DCO)

To keep the IP (Intellectual Property) clean for both our community and commercial users, we use a DCO process. By adding a `Signed-off-by` line to your commit messages, you certify that:

1. You created the contribution or have the right to submit it under the project's license (ELv2).
2. You grant **Meister DEV UG (haftungsbeschränkt)** a non-exclusive, perpetual, worldwide, sublicensable license to use, modify, and distribute your contribution, including the right to sell it under a commercial license.

**How to sign your work:**
Use the `-s` flag when committing:
`git commit -s -m "My informative commit message"`

# Submitting a pull request

1. Fork the repository and create a new branch for your changes.
2. Make your changes and commit them with clear and descriptive messages.
3. Make sure to use the style and conventions used in the existing codebase. Install the pre-commit hook with `bash scripts/setup-hooks.sh` or `scripts/setup-hooks.ps1`, and install the formatter version that CI uses with `dotnet tool install --global JetBrains.ReSharper.GlobalTools --version 2026.3.0.2`. The hook also needs Python 3.
4. Push your changes to your fork and submit a pull request to the main repository.

## Licensing Boundaries

This repository uses one ELv2 source tree with explicit commercial-capability classification.

- Before adding new files, check `LICENSE` and `LICENSING.md` to determine whether the file primarily implements community/shared behavior or commercial-only functionality.
- ELv2 files should keep the standard ELv2 header.
- Files that primarily implement commercial-only functionality may add a short notice saying that a commercial license is required to activate or use that functionality.
- Do not claim a different source-code license for a file unless the repo's licensing model actually changes.

The pre-commit hook checks the staged changes. For backend source files, it formats the files, builds the solution and runs the backend tests. For files under `frontend/`, it runs the type check and the frontend tests. The checks run in parallel. If the formatter changes a file, the commit fails. Stage the formatted file and commit again. A staged backend file that also has unstaged changes cannot be formatted, so the hook rejects the commit until the file is staged completely or restored. A commit whose staged content already passed the backend checks or the frontend checks in an earlier commit, such as the squash of a reviewed branch, skips those checks; the format check always runs. The hook records a passed check only when the working tree holds no unstaged change and no untracked file, because the build and the tests read the working tree, and a record counts for seven days.

CI checks the formatting of all backend source files and runs the full backend and frontend test suites on every pull request.

# Size of pull requests

We encourage small, focused pull requests that are easier to review and merge. If you have a large change, consider breaking it down into smaller pieces or discussing it with the maintainers before submitting.

# AI contributions

We also welcome contributions that involve AI-generated content, such as documentation, code comments, or even code itself. Please state if you have used AI to generate any part of your contribution. We ask that you review and verify any AI-generated content for accuracy and quality before submitting, as we want to maintain a high standard for our codebase and documentation.

Additionally we encourage contributors of AI-generated content to verify that the contribution does not contain any sensitive or private information, and that it complies with our code of conduct and contribution guidelines, as well as any applicable laws and regulations.

Thanks,
the Meister DEV team
