# Releasing the SDK packages

The steps for publishing `Ignis.Plugins.Protocol`, `Ignis.Plugins.Sdk` and `Ignis.Plugins.Templates` to nuget.org,
in order. The three packages share one version, `IgnisPluginSdkVersion` in `src/PluginPackaging/PluginPackages.props`
(SemVer, independent of Ignis's own version). The packages carry their symbols embedded (embedded PDBs and
SourceLink), so there are no symbol packages to push.

Everything the steps need is built and checked on every CI run (`.github/workflows/ci.yml`); what is left is what
only the owner can do: the Ignis release check, the nuget.org Trusted Publishing policy, the tag and the homepage.

A version pushed to nuget.org can never be deleted, only hidden. Take the steps in this order and stop at the first
one that fails. The packages go out before the page that links them.

## The first release, 1.0.0

1.0.0 was released on 2026-12-04, from the tag `sdk-v1.0.0`. The steps are kept as they were taken; later releases
refer to them by number.

1. **Check that the Ignis release the template asks for is out.** `IgnisPluginMinIgnisVersion` in
   `src/PluginPackaging/PluginPackages.props` is the Ignis version the template writes as `minIgnisVersion` into every
   new plugin (`2.1.0`). That release must be live on the Microsoft Store
   (https://apps.microsoft.com/detail/9PKBMN42WRW2). This repository cannot see Ignis's releases, so the check is
   run by hand, with the latest Ignis release:

   ```powershell
   pwsh build/check-sdk-release.ps1 -Tag sdk-v1.0.0 -LatestIgnisTag v<latest Ignis release>
   ```

   It fails while `IgnisPluginMinIgnisVersion` is later than that release. Without `-LatestIgnisTag` it prints
   `Ignis version not checked` and does not fail; that is what the release workflow runs. If the version has to
   change, also change the hard-coded `2.1.0` in `docs/developer-guide.md` (`minIgnisVersion` in the two example
   `plugin.json` files and `ignisVersion` in the example `initialize` message; search for `2.1.0`).
2. **Check the user-facing paths and names against the Store build of Ignis**, in the guide and in the text that
   goes into the packages. A Store (MSIX) app may keep its data somewhere else than a normal install; if so, fix the
   text. Text packed into 1.0.0 can't change once the packages are on nuget.org (only a new version can), so do this
   before the tag. Measured on 2026-11-21: a packaged (Store) app writes AppData folders that don't exist yet into its
   own package folder, so a Store-only user's Ignis data folder is
   `%LOCALAPPDATA%\Packages\MortenBrudvik.Ignis_x7deb10xce5bj\LocalCache\Local\Ignis` (settings and launch history:
   `...\LocalCache\Roaming\Ignis`), and only where the installer build made `%LOCALAPPDATA%\Ignis` first does the
   Store build use that. The guide names this "Ignis's data folder" with both locations, and the template's README
   names both. Check that it is still so (to measure it again, use a Windows account that has only ever had the
   Store build: on an account where the installer build made `%LOCALAPPDATA%\Ignis` the answer is wrong). What to
   check:
   - The guide (`docs/developer-guide.md`; search it for `data folder` and `%LOCALAPPDATA%`): the definition of
     Ignis's data folder and the paths under it (`Plugins\<id>`, `PluginData\<id>`, `Logs\Plugins\<id>.log`,
     `Logs\Ignis.log`, `Secrets\<id>.secrets`), the hotkey (Win+Alt+Space) and the tray menu's "Settings..." entry.
   - The template's README (`src/Ignis.Plugins.Templates/content/ignis-plugin/README.md`, which every new plugin
     gets): the tray menu's "Settings..." entry, "Plugins" and "Install plugin" in Settings, **View log** on the
     plugin's card, and the log's two locations.
   - The nuget.org READMEs (`src/PluginPackaging/README.Sdk.md`, `README.Protocol.md` and `README.Templates.md`):
     "Settings, Plugins, Install plugin".
3. **Move each library's `PublicAPI.Unshipped.txt` into its `PublicAPI.Shipped.txt`**
   (`src/Ignis.Plugins.Protocol/` and `src/Ignis.Plugins.Sdk/`), leaving `#nullable enable` in the now-empty
   Unshipped file. `build/check-sdk-release.ps1` refuses a release version with entries left in Unshipped. For 1.0.0
   this is already done; check that it is. Commit.
4. **Put the work on `main`.** The dry run in step 5 can only be started from a workflow that exists on the default
   branch, and the tag in step 6 must point at a commit on `main` that holds step 3's move. Push to `main` (through a
   pull request if you like) and wait for CI to pass; note the commit (`git log -1` on `main`).
5. **Let the workflow publish, with nuget.org's Trusted Publishing.** No API key is made or stored: nuget.org limits
   keys to 30 days, and the push job instead trades GitHub's OIDC token for a key that lasts an hour (`NuGet/login`).
   - On nuget.org, signed in: your user name, then **Trusted Publishing**, then add a policy. Repository owner
     `mortenbrudvik`, repository `ignis-plugins`, workflow file `sdk-release.yml` (the file name only), environment
     `nuget`; the scopes allow new packages and new versions, for the glob `Ignis.Plugins.*` (the ids do not exist
     yet).
   - In the repository's settings (Environments), create the environment `nuget`, add yourself as a required
     reviewer, and add the environment secret `NUGET_USER`: your nuget.org profile name, not your email address. Only
     the workflow's push job runs in that environment, and it waits for your approval. Leave "Prevent self-review"
     off: you both push the tag and approve the job, and with it on you could not approve your own run.

   Then run the workflow `SDK release` (`.github/workflows/sdk-release.yml`) by hand on `main`, once. Started by hand
   it is a dry run: it builds, tests, packs, checks the template and the plugin packaging, and pushes nothing (the
   push job is skipped; `push-rehearsal` runs its steps instead, downloading the packages and pushing them into a local
   folder). Download the `packages` artifact and look at the three packages. Open the two library
   packages (`Ignis.Plugins.Protocol`, `Ignis.Plugins.Sdk`) in NuGet Package Explorer and check that their Health
   shows Source Link and Deterministic as valid; that needs the commit on GitHub, which it is since step 4.
6. **Tag and push.** The tag must be `sdk-v` followed by `IgnisPluginSdkVersion`, on the commit from step 4:

   ```powershell
   git tag sdk-v1.0.0 <that commit>
   git push origin sdk-v1.0.0
   ```

   When the `release` job has passed, approve the `push` job (it waits for the `nuget` environment's reviewer),
   watch it push the three packages, and check them on nuget.org: each package page shows its README, and its Source
   repository link opens the release commit in this repository.

   If the `push` job fails, look first at whether anything reached nuget.org
   (`https://api.nuget.org/v3-flatcontainer/<id in lower case>/index.json` lists a package's versions; a 404 means it
   has none):
   - **Nothing was pushed, and the fix is in this repository** (the workflow or a script): a re-run of the run uses
     the files at the tagged commit, so it would fail again. Fix it on `main` (step 4, with a dry run), then move the
     tag to the fixed commit: `git push origin :refs/tags/sdk-v<version>`, `git tag -f sdk-v<version> <fixed commit>`,
     `git push origin sdk-v<version>`. The packages then name the fixed commit. This happened with 1.0.0: the push
     command's wildcard matched no files on Windows (fixed by `build/push-plugin-sdk.ps1`).
   - **Nothing was pushed, and the cause was outside** (nuget.org, the sign-in, a network error): re-run the failed
     job and approve it again.
   - **Some packages were pushed**: re-run the failed job; `build/push-plugin-sdk.ps1` skips a version that is already
     on nuget.org.
   - Never move a tag once any package of that version is on nuget.org: the version can't be deleted, so fix it in a
     new version.
7. **Publish the guide page.** The page https://brudvik.com/ignis/plugins is made from `docs/developer-guide.md` and
   lives in the homepage repository (`public/ignis/plugins/index.html`, with the entry in `public/sitemap.xml`):
   - Check that the page's lede paragraph (the first paragraph, under the title) links the Store listing and this
     repository (https://github.com/mortenbrudvik/ignis-plugins). The guide tool leaves the lede alone, so a change
     there is made by hand in the page.
   - In a checkout of the homepage repository, on a branch, re-run the guide tool from the root of this repository,
     with `<homepage>` the root of that checkout:

     ```powershell
     dotnet run --project tools/PluginGuidePage -- --guide docs/developer-guide.md --page <homepage>/public/ignis/plugins/index.html --sitemap <homepage>/public/sitemap.xml
     ```

   - In the homepage repository, commit what changed, then run its tests (`npm test`; one of them checks the
     sitemap's date against the page's last commit, so it fails until the change is committed) and look at the page
     (`npm run serve`).
   - Merge the branch into the homepage's `main` and push it (pushing `main` publishes the page).

## Later releases

1. Change what has to change. A change to the public API is listed in `PublicAPI.Unshipped.txt` (the build says
   which lines); a release moves it to Shipped (as in step 3). Choose the version by SemVer: the packages are public
   API, so a breaking change is a major version.
2. Bump `IgnisPluginSdkVersion` in `src/PluginPackaging/PluginPackages.props`, and change the version in the guide's
   hand-made project (`<PackageReference Include="Ignis.Plugins.Sdk" Version="1.0.0" />` in
   `docs/developer-guide.md`) by hand to match. If `IgnisPluginMinIgnisVersion` changes, change the guide's
   hard-coded `2.1.0`s by hand too, as in step 1.
3. Put the work on `main` (step 4), check that
   `pwsh build/check-sdk-release.ps1 -Tag sdk-v<version> -LatestIgnisTag v<latest Ignis release>` passes (step 1),
   run the workflow by hand on `main` (step 5's dry run), then tag and push `sdk-v<version>` (step 6).
4. When the packages are on nuget.org, re-run the guide tool and publish the page (step 7) if the guide changed.

## Running the checks yourself

```powershell
pwsh build/pack-plugin-sdk.ps1 -OutputDir artifacts/packages      # packs the three packages and checks them
pwsh build/test-plugin-template.ps1                               # makes plugins from the template and publishes them
pwsh build/test-plugin-packaging.ps1                              # dotnet publish refuses a broken plugin.json
pwsh build/check-sdk-release.ps1 -Tag sdk-v1.0.0 -LatestIgnisTag v<latest Ignis release>   # the tag, minIgnisVersion and the API baseline
pwsh build/push-plugin-sdk.ps1 -PackageDir artifacts/packages -Source artifacts/feed   # the push, into a local folder
```

The two plugin scripts run real Native AOT publishes (a minute or so each) and need the C++ build tools.
