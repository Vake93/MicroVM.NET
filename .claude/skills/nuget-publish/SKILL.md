---
name: nuget-publish
description: Build the NuGet packages for a release into artifacts/packages, ready for nuget.org. Picks the next version, builds both agents and all five packages from a clean, pushed commit, checks what is in them and boots a VM from a new app that uses them. Puts them in a draft GitHub release, publishes nothing, and gives the user the commands that do. Use when asked to publish, release or pack the NuGet packages, or to make a preview release.
argument-hint: "[preview suffix, such as preview.1]"
---

# Build the packages for nuget.org

Argument: a suffix for a preview, such as `preview.1` (default: none, a normal release).

Rules for the whole run:

- Never publish. Don't run `dotnet nuget push`, and don't ask for an API key: a version on nuget.org can't be replaced or
  used again, so the user does that. Don't publish the draft GitHub release that the build makes either.
- Don't commit or push unless the user asks.
- Run it on an x64 host: an arm64 one can't build the x64 agent.

## 1. Before building

```sh
git fetch
git status -sb
git log --oneline -5
```

`Pack --publish` stops if there are uncommitted changes, the commit isn't pushed, or `openvmm` or a kernel isn't in its
GitHub release (target `Upload` adds it). If so, show the user what is missing and ask. A release comes from `main`: if
another branch is checked out, or `main` is behind `origin/main`, ask too.

The version is chosen by the build: one patch above the newest on nuget.org, or `VersionPrefix` in
`Directory.Build.props` when that is higher. A patch must not break apps, so look at what changed since the last release.
Each package names its commit:

```sh
curl -sS https://api.nuget.org/v3-flatcontainer/microvm.net/index.json                         # every version
curl -sS https://api.nuget.org/v3-flatcontainer/microvm.net/1.0.0/microvm.net.nuspec           # repository commit="..."
git log --oneline <that commit>..HEAD
git diff <that commit>..HEAD -- src/MicroVM
```

The public API is spread over the files of `src/MicroVM`, next to internal code: look for changed `public` types and
members.

New public API calls for a new minor version, and a breaking change for a new major one. Then stop and suggest the
number: `VersionPrefix` has to be raised, committed and pushed first. If nothing under `src`, `kernel` or `third_party`
changed, say that a release would bring nothing new.

The release's notes link to `docs/test-runs.md` in this commit. For each host in its first table, look at what changed since
the commit that was tested:

```sh
git diff --stat <tested commit> HEAD -- src kernel third_party
```

Say which hosts have tested this code, and what is skipped or not covered. If a host is behind by more than comments, or the
table isn't up to date, ask whether to run the tests there and commit the results first, or to go on.

## 2. Build

```sh
dotnet run build/build.cs -- --target=Pack --publish [--version-suffix=preview.1]
```

It takes a few minutes, prints the version and writes to `artifacts/packages`, which it empties first. If nuget.org can't
be reached it stops: don't work around that with a version of your own.

It ends by putting the packages in a draft GitHub release, `v<version>`, with `gh`, which must be logged in with write
access. Packing the same version again replaces the packages in the draft and keeps its notes.

## 3. Check

- Six files, all with the version that was printed: `MicroVM.NET` as `.nupkg` and `.snupkg`, and
  `MicroVM.NET.Runtime.{win-x64,linux-x64,linux-arm64,osx-arm64}`.
- Each names this commit (a package is a zip file): `unzip -p <package> '*.nuspec' | grep commit=` gives
  `git rev-parse HEAD`.
- `MicroVM.NET` depends on the four runtime packages in the same version.
- No size is far from the last release's. nuget.org takes at most 250 MB for a package.

Then use them as a new app does. Put this in `app.cs` in a new, empty folder outside the repository, with the version and
the full path of `artifacts/packages` filled in:

```csharp
#:package MicroVM.NET@VERSION
#:property RestoreAdditionalProjectSources=PACKAGES
#:property PublishAot=false
using MicroVM;

await using LinuxVm vm = await LinuxVm.StartAsync(new() { Image = "alpine", StartMainProcess = false });
Console.Write((await vm.ExecAsync(["uname", "-a"])).StandardOutput);
```

Run it with an empty package folder of its own. In the usual one, these packages would stay and hide the ones from
nuget.org later:

```sh
NUGET_PACKAGES="$PWD/packages" dotnet run app.cs
```

It must print the guest's `uname`. Delete the folder afterwards.

## 4. Hand over

Report the version, the commit, the files with their sizes, what changed since the last release, and what wasn't checked.
Suggest a short text on what changed for the notes of the draft release, with the draft's link.

Then give the user the two commands that the build printed, in this order: the push to nuget.org, then the one that
publishes the draft release, as "Latest" unless it is a preview. If an upload ends halfway, running it again with
`--skip-duplicate` sends the rest. nuget.org needs a few minutes before it lists a new version: publish the draft after
that.
