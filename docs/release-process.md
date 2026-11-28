# Release process

Merges to `main` build and publish staging versions:

- Web: a Cloudflare Pages preview on the `staging` branch: <https://staging.dotnetinternals.pages.dev>.
- Android: the Google Play internal testing track.
- Windows: the configured Microsoft Store package flight and a workflow artifact.

Pull requests also receive Cloudflare Pages previews.
Successful pushes to `features/**` branches receive branch-alias previews as well.

Keep one draft GitHub release for the next version before merging work intended for that release.
Staging workflows use its tag and release notes for versioning the test builds.

Publishing a GitHub release starts [Promote Release](../.github/workflows/release.yml).
It downloads the successful staging artifacts for the release commit,
so the exact staging builds that were tested are promoted rather than rebuilt.

The repository administrator needs to configure:

1. Cloudflare Pages for direct upload.
   Disable Git-connected automatic builds, with `main` as the project's production branch.
2. A GitHub `staging` environment restricted to `main`.
   Store the staging secrets:
   - `CLOUDFLARE_API_TOKEN`
   - `CLOUDFLARE_ACCOUNT_ID`
   - `KEYSTORE_BASE64`
   - `KEYSTORE_PASSWORD`
   - `PLAY_SERVICE_ACCOUNT_JSON`
   - `STORE_ASSOCIATION_FILE_CONTENT`
   - `STORE_TENANT_ID`
   - `STORE_CLIENT_ID`
   - `STORE_CLIENT_SECRET`
   Also configure the `STORE_PACKAGE_FLIGHT_ID` environment variable.
3. A GitHub `production` environment restricted to release tags matching `v*`.
   Require reviewers and store production secrets:
   - `CLOUDFLARE_API_TOKEN`
   - `CLOUDFLARE_ACCOUNT_ID`
   - `PLAY_SERVICE_ACCOUNT_JSON`
   - `STORE_TENANT_ID`
   - `STORE_CLIENT_ID`
   - `STORE_CLIENT_SECRET`

The Cloudflare tokens require Cloudflare Pages edit access.
Use separate Cloudflare and Google Play credentials for staging and production where possible.
The Android production credential needs permission to assign an existing internal version to the production track;
the staging credential only needs permission to release to testing tracks.
