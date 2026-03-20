# MergeShelveSet

MergeShelveSet is a small TFVC command-line utility that takes the file changes from a shelveset created in one branch and applies them into your local workspace for another branch, so you can review and check them in there.

## What It Does

1. Queries the shelveset for every changed file under the source branch (`tf status /shelveset:...`).
2. Translates each server path from the source branch to the equivalent path in the target branch.
3. For each changed file it fetches the exact shelved content via `tf view /shelveset:...` (binary-safe).
4. Applies the change in your target workspace:
   - **edit / rename** — checks out the target file, then overwrites it with the shelved content.
   - **add** — writes the file and pends it as an add (`tf add`).
   - **delete** — pends a delete (`tf delete`).
5. Optionally creates a new shelveset in the target workspace (`/newshelve:`).

> **Note:** This tool applies (overwrites), it does **not** three-way merge. If the same file has been edited independently in the target branch, those edits will be overwritten. Review the pending changes carefully before checking in.

## Supported Change Types

| Change type | Behaviour |
|-------------|-----------|
| `edit`      | Check out + overwrite with shelved content |
| `add`       | Write file + `tf add` |
| `delete`    | `tf delete` |
| `rename`    | Applied as an edit of the target path; old-path deletion must be done manually |
| `branch` / `merge` | Content copied to target path as an edit |

## Prerequisites

- Windows with Visual Studio 2017, 2019, or 2022 installed (provides `tf.exe`).
- Both the **source** and **target** branches must be **mapped in your TFS workspace**.
- Run the tool from a directory that is inside your mapped TFS workspace.
- You must have permission to read the shelveset and pend changes in the target workspace.

## Build

.NET Framework 4.7.2 console application. Build with the .NET SDK or MSBuild:

```powershell
dotnet build MergeShelveSet.sln -c Release
# Output: MergeShelveSet\bin\Release\MergeShelveSet.exe
```

## Usage

```text
MergeShelveSet <shelvesetName> <sourceBranch> <targetBranch> [options]
```

### Arguments

| Argument | Description |
|----------|-------------|
| `shelvesetName` | Name of the shelveset to migrate |
| `sourceBranch` | TFS server path where the shelveset was created (e.g. `$/Project/Dev`) |
| `targetBranch` | TFS server path of the branch to apply changes into (e.g. `$/Project/Main`) |

### Options

| Option | Description |
|--------|-------------|
| `/owner:<user>` | Shelveset owner, e.g. `DOMAIN\alice`. Defaults to the current user. |
| `/newshelve:<name>` | After applying, create a new shelveset with this name in the target workspace. |
| `/tf:<path>` | Full path to `tf.exe`. Auto-detected from common VS install paths if omitted. |
| `/dryrun` | Show what would be done without making any changes. |
| `/noprompt` | Skip the confirmation prompt. |

## Examples

Preview what would be applied:

```powershell
MergeShelveSet.exe MyFix $/Project/Dev $/Project/Main /dryrun
```

Apply the changes (leaves them as pending changes ready to check in):

```powershell
MergeShelveSet.exe MyFix $/Project/Dev $/Project/Main
```

Apply and immediately re-shelve under a new name in the target branch:

```powershell
MergeShelveSet.exe MyFix $/Project/Dev $/Project/Main /newshelve:MyFix_Main
```

Specify shelveset owner and a custom `tf.exe`:

```powershell
MergeShelveSet.exe MyFix $/Project/Dev $/Project/Main /owner:DOMAIN\alice /tf:"C:\Program Files\Microsoft Visual Studio\2022\Enterprise\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe"
```

## Recommended Workflow

1. Ensure your target branch workspace has no unrelated pending changes (or that you understand them).
2. Run with `/dryrun` to see exactly which files will be affected.
3. Run without `/dryrun` to apply the changes.
4. Review the pending changes in Visual Studio or with `tf status`.
5. Resolve any conflicts or overwrites manually using your diff/merge tool.
6. Check in from the target branch workspace, or use `/newshelve:` to shelve them first.

## Exit Codes

| Code | Meaning |
|------|---------|
| `0` | All changes applied successfully. |
| `1` | One or more errors occurred (see console output). |

## Troubleshooting

### `tf.exe` is not found

Use `/tf:<path>` to provide the full path, or run from a Visual Studio Developer Command Prompt where `tf.exe` is already on `PATH`.

### "Could not find a local workspace mapping"

The target branch must be mapped in your current TFS workspace. Run `tf workfold` to verify, and make sure you are running MergeShelveSet from a directory inside that workspace.

### Files are checked out but content is unchanged

Upgrade to the latest build — an earlier version used `/version:S` which is not supported by all `tf.exe` versions. The current version uses `/shelveset:` instead.

### Rename changes

Renames are applied as a content copy to the renamed (target) path. The old path is not automatically deleted in the target branch. Delete it manually and pend a `tf delete` if needed.

- TFVC could not pend the required change in the target workspace.
- The source shelveset includes changes outside simple add, edit, or delete content operations.