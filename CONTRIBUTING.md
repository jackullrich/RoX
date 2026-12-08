# Contributing to RoX

## Before you open a pull request

- Build Release with zero warnings and run the full test suite:

  ```powershell
  dotnet build RoX.sln -c Release
  dotnet test RoX.sln -c Release --no-build --no-restore
  ```

- Add a regression test for every transformation bug you fix.
- Use a fixed `--seed` in bug reports so the failure can be reproduced.
- Keep the change focused. A pass leaves code as written when it cannot show
  that a rewrite is safe.

## AI usage policy

AI tools are allowed and encouraged. Use them for code and for issues and pull requests.

A large change written entirely by a model is usually a burden, not a
contribution. RoX is limited by the time it takes to review and maintain code,
not by how fast code can be produced.

When you use an AI tool:

- **Validate.** A person reads, builds and tests everything before the pull
  request is opened.
- **Reuse.** Models tend to write a new helper for everything and not understand code that is already available to them in the project. Strive for code reuse where possible.
- **Be concise.** Long explanations and heavy commenting cost reviewers time.
- **No emojis or bothersome Unicode characters like arrows.**

We want your contribution, not a model's unreviewed output.

This policy was inspired by
[AsmResolver's](https://github.com/Washi1337/AsmResolver/issues/782).
