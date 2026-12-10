# Contributing

This is a portfolio lab for senior cloud / platform roles. It has one maintainer but is run like a team repository.

1. Branch from `main` as `feature/<topic>` and open a pull request; never push to `main` directly.
2. Keep pull requests small, with a summary and a test plan. CI must be green before merge.
3. Add or update tests for every behaviour change. Local check: `dotnet test EventPaymentsSaga.sln`
4. Never commit secrets, connection strings, real personal data, Terraform state or `.env` files.
   Use user-secrets, environment variables or Key Vault references.
5. Record decisions that are costly to reverse as an ADR (template:
   [platform-golden-path/docs/adr/0000-template.md](https://github.com/smarudya/platform-golden-path/blob/main/docs/adr/0000-template.md)).
6. Keep the "limits" / "lab vs production" sections honest when behaviour changes.

Security issues: please open a private security advisory on GitHub instead of a public issue.
