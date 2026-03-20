using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace MergeShelveSet
{
	internal static class Program
	{
		private static string _tfExePath;

		private static int Main(string[] args)
		{
			Console.WriteLine("MergeShelveSet - Migrate a TFS shelveset to another branch");
			Console.WriteLine();

			if (args.Length < 3)
			{
				PrintUsage();
				return 1;
			}

			string shelvesetName = args[0];
			string sourceBranch  = args[1].TrimEnd('/');   // e.g. $/Project/BranchA
			string targetBranch  = args[2].TrimEnd('/');   // e.g. $/Project/BranchB

			string owner           = null;
			string newShelvesetName = null;
			bool   dryRun          = false;
			bool   noPrompt        = false;

			_tfExePath = FindTfExe();

			for (int i = 3; i < args.Length; i++)
			{
				if (args[i].StartsWith("/owner:", StringComparison.OrdinalIgnoreCase))
					owner = args[i].Substring(7);
				else if (args[i].StartsWith("/newshelve:", StringComparison.OrdinalIgnoreCase))
					newShelvesetName = args[i].Substring(11);
				else if (args[i].StartsWith("/tf:", StringComparison.OrdinalIgnoreCase))
					_tfExePath = args[i].Substring(4);
				else if (args[i].Equals("/dryrun", StringComparison.OrdinalIgnoreCase))
					dryRun = true;
				else if (args[i].Equals("/noprompt", StringComparison.OrdinalIgnoreCase))
					noPrompt = true;
			}

			if (_tfExePath == null)
			{
				Console.Error.WriteLine("ERROR: Could not find tf.exe. Use /tf:<path> to specify the full path.");
				return 1;
			}

			string shelvesetSpec = owner != null ? $"{shelvesetName};{owner}" : shelvesetName;

			Console.WriteLine($"Shelveset : {shelvesetSpec}");
			Console.WriteLine($"Source    : {sourceBranch}");
			Console.WriteLine($"Target    : {targetBranch}");
			Console.WriteLine($"TF.exe    : {_tfExePath}");
			Console.WriteLine($"Dry Run   : {dryRun}");
			Console.WriteLine();

			// ── Step 1: list files in the shelveset ─────────────────────────────────
			var changes = GetShelvesetChanges(shelvesetSpec, sourceBranch);
			if (changes == null)
			{
				Console.Error.WriteLine("ERROR: Failed to retrieve shelveset changes. " +
					"Make sure you are running from inside a mapped TFS workspace.");
				return 1;
			}

			if (changes.Count == 0)
			{
				Console.Error.WriteLine($"No changes found in shelveset '{shelvesetSpec}' " +
					$"under source branch '{sourceBranch}'.");
				return 1;
			}

			Console.WriteLine($"Found {changes.Count} change(s):");
			foreach (var c in changes)
				Console.WriteLine($"  {c.ChangeType,-12} {c.ServerPath}");
			Console.WriteLine();

			// ── Step 2: resolve local-workspace root for the target branch ──────────
			string targetWorkspaceRoot = GetWorkspaceMappingRoot(targetBranch);
			if (targetWorkspaceRoot == null)
			{
				Console.Error.WriteLine($"ERROR: Could not find a local workspace mapping for '{targetBranch}'.");
				Console.Error.WriteLine("Make sure the target branch is mapped in your TFS workspace " +
					"and run this tool from within that workspace.");
				return 1;
			}
			Console.WriteLine($"Target workspace root: {targetWorkspaceRoot}");
			Console.WriteLine();

			if (!noPrompt && !dryRun)
			{
				Console.Write("Proceed? (y/n): ");
				if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
				{
					Console.WriteLine("Aborted.");
					return 0;
				}
				Console.WriteLine();
			}

			// ── Step 3: apply each change to the target workspace ───────────────────
			int errorCount = 0;
			string workingDir = Directory.GetCurrentDirectory();

			foreach (var change in changes)
			{
				string targetServerPath = MapServerPath(change.ServerPath, sourceBranch, targetBranch);
				string targetLocalPath  = ServerPathToLocal(targetServerPath, targetBranch, targetWorkspaceRoot);

				Console.WriteLine($"[{change.ChangeType}]");
				Console.WriteLine($"  {change.ServerPath}");
				Console.WriteLine($"  -> {targetServerPath}");
				if (!dryRun)
					Console.WriteLine($"  Local: {targetLocalPath}");

				if (!dryRun)
				{
					bool ok = ApplyChange(change, targetServerPath, targetLocalPath, shelvesetSpec, workingDir);
					if (!ok)
					{
						Console.Error.WriteLine("  ERROR applying this change.");
						errorCount++;
					}
					else
					{
						Console.WriteLine("  OK");
					}
				}
				Console.WriteLine();
			}

			if (dryRun)
			{
				Console.WriteLine("Dry run complete – no changes were made.");
				return 0;
			}

			// ── Step 4 (optional): create a new shelveset in the target branch ──────
			if (newShelvesetName != null)
			{
				if (errorCount > 0)
				{
					Console.Error.WriteLine($"Skipping shelveset creation because {errorCount} error(s) occurred.");
				}
				else
				{
					Console.WriteLine($"Creating shelveset '{newShelvesetName}' ...");
					// Run tf shelve from within the target workspace root so that only
					// files in that workspace are included.
					var result = RunTf($"shelve /replace /recursive /noprompt \"{newShelvesetName}\"",
						targetWorkspaceRoot);
					if (!result.Success)
					{
						Console.Error.WriteLine($"ERROR creating shelveset: {result.Output}");
						errorCount++;
					}
					else
					{
						Console.WriteLine($"Shelveset '{newShelvesetName}' created.");
					}
				}
			}

			Console.WriteLine();
			if (errorCount == 0)
				Console.WriteLine("Done. All changes applied successfully.");
			else
				Console.WriteLine($"Done with {errorCount} error(s). Review the output above.");

			return errorCount > 0 ? 1 : 0;
		}

		// ── Shelveset status parsing ─────────────────────────────────────────────────

		private static List<ShelvedChange> GetShelvesetChanges(string shelvesetSpec, string sourceBranch)
		{
			// /format:detailed gives us per-file change-type and local-path lines
			var result = RunTf($"status /shelveset:\"{shelvesetSpec}\" /format:detailed /recursive /noprompt");

			// tf.exe exits 0 even when listing; a non-empty output with server paths is success
			if (result.ExitCode != 0 && string.IsNullOrWhiteSpace(result.Output))
				return null;

			return ParseStatusOutput(result.Output, sourceBranch);
		}

		private static List<ShelvedChange> ParseStatusOutput(string output, string sourceBranchFilter)
		{
			var changes = new List<ShelvedChange>();
			ShelvedChange current = null;

			foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
			{
				string line = rawLine.Trim();

				// ── Server-path line ────────────────────────────────────────────────
				// Formats seen in the wild:
				//   $/Path/File.cs
				//   $/Path/File.cs;C123
				//   $/Path/File.cs: edit
				//   $/Path/File.cs: edit, lock
				if (line.StartsWith("$/"))
				{
					string serverPath = line;
					string changeType = null;

					// Inline change type after colon: "$/path: edit"
					int colonIdx = line.IndexOf(':');
					if (colonIdx > 0 && !line.Substring(0, colonIdx).Contains(' '))
					{
						serverPath = line.Substring(0, colonIdx).Trim();
						changeType = line.Substring(colonIdx + 1).Trim().ToLowerInvariant();
						changeType = changeType.Split(',')[0].Trim();
					}

					// Strip changeset suffix: $/path;C123
					int semiIdx = serverPath.IndexOf(';');
					if (semiIdx > 0)
						serverPath = serverPath.Substring(0, semiIdx);

					// Filter to source branch only
					if (!serverPath.StartsWith(sourceBranchFilter + "/", StringComparison.OrdinalIgnoreCase) &&
						!serverPath.Equals(sourceBranchFilter, StringComparison.OrdinalIgnoreCase))
					{
						current = null;
						continue;
					}

					current = new ShelvedChange { ServerPath = serverPath, ChangeType = changeType ?? "edit" };
					changes.Add(current);
					continue;
				}

				if (current == null)
					continue;

				// ── Change-type line ────────────────────────────────────────────────
				// "Change    : edit"  or  "change  : add, encoding"
				var changeMatch = Regex.Match(line, @"^[Cc]hange\s*:\s*(.+)$");
				if (changeMatch.Success)
				{
					string ct = changeMatch.Groups[1].Value.Trim().ToLowerInvariant();
					// Normalise: "edit, encoding" -> "edit"
					current.ChangeType = ct.Split(',')[0].Trim();
					continue;
				}

				// ── Local-path line ─────────────────────────────────────────────────
				// "Local item: [MACHINE] C:\path\file.cs"  or  "local   : C:\path"
				var localMatch = Regex.Match(line,
					@"^[Ll]ocal(?:\s+[Ii]tem)?\s*:\s*(?:\[.+?\]\s*)?(.+)$");
				if (localMatch.Success)
					current.LocalPath = localMatch.Groups[1].Value.Trim();
			}

			return changes;
		}

		// ── Workspace mapping ────────────────────────────────────────────────────────

		/// <summary>
		/// Returns the local root for the given TFS server path by asking tf workfold.
		/// e.g. "$/Project/BranchB" -> "D:\workspace\BranchB"
		/// </summary>
		private static string GetWorkspaceMappingRoot(string serverBranchPath)
		{
			var result = RunTf($"workfold \"{serverBranchPath}\" /noprompt");
			if (!result.Success && string.IsNullOrWhiteSpace(result.Output))
				return null;

			// Output contains lines like:  $/Project/BranchB: D:\workspace\BranchB
			var match = Regex.Match(result.Output,
				Regex.Escape(serverBranchPath) + @"\s*:\s*(.+)",
				RegexOptions.IgnoreCase | RegexOptions.Multiline);

			if (match.Success)
				return match.Groups[1].Value.Trim();

			// Fallback: grab the first local path on a "$/ : local" line
			var fallback = Regex.Match(result.Output,
				@"^\s*\$/.+:\s*(.:\\[^\r\n]+)",
				RegexOptions.Multiline);

			return fallback.Success ? fallback.Groups[1].Value.Trim() : null;
		}

		/// <summary>
		/// Translates a target server path to a local file system path using the known
		/// workspace root for the target branch.
		/// </summary>
		private static string ServerPathToLocal(string serverPath, string targetBranch, string localRoot)
		{
			string relPath = serverPath.Substring(targetBranch.Length).TrimStart('/').Replace('/', '\\');
			return Path.Combine(localRoot, relPath);
		}

		// ── Applying changes ─────────────────────────────────────────────────────────

		private static bool ApplyChange(ShelvedChange change, string targetServerPath,
			string targetLocalPath, string shelvesetSpec, string workingDir)
		{
			string ct = change.ChangeType.ToLowerInvariant();

			if (ct.Contains("delete"))
			{
				if (!File.Exists(targetLocalPath) && !Directory.Exists(targetLocalPath))
				{
					Console.Error.WriteLine($"  Skipping delete – target does not exist locally: {targetLocalPath}");
					return true; // not a fatal error
				}
				var r = RunTf($"delete \"{targetLocalPath}\" /noprompt", workingDir);
				return r.Success;
			}

			if (ct.Contains("rename"))
			{
				Console.WriteLine("  NOTE: Rename changes are applied as an edit of the target path. " +
					"You may need to manually handle the old-path deletion.");
				// Fall through to content copy
			}

			// For add / edit / rename / branch / merge: copy shelved content
			bool isAdd = ct.Contains("add") || !File.Exists(targetLocalPath);

			if (!isAdd)
			{
				// Check the file out before overwriting
				var co = RunTf($"checkout \"{targetLocalPath}\" /noprompt", workingDir);
				if (!co.Success)
				{
					// Older tf.exe uses "edit" instead of "checkout"
					co = RunTf($"edit \"{targetLocalPath}\" /noprompt", workingDir);
					if (!co.Success)
					{
						Console.Error.WriteLine($"  Could not check out file: {co.Output}");
						return false;
					}
				}
			}

			// Retrieve shelved content and write to target local path
			bool fetched = FetchShelvedContent(change.ServerPath, shelvesetSpec, targetLocalPath, workingDir);
			if (!fetched)
				return false;

			if (isAdd)
			{
				// Ensure TFS knows about the new file
				var add = RunTf($"add \"{targetLocalPath}\" /noprompt", workingDir);
				if (!add.Success)
				{
					Console.Error.WriteLine($"  Warning: 'tf add' returned non-zero: {add.Output}");
					// Not fatal – the file is already on disk
				}
			}

			return true;
		}

		/// <summary>
		/// Retrieves the shelved version of a file using "tf view /version:S&lt;spec&gt;" and
		/// writes the raw bytes to <paramref name="outputPath"/>.  Binary-safe.
		/// </summary>
		private static bool FetchShelvedContent(string sourceServerPath, string shelvesetSpec,
			string outputPath, string workingDir)
		{
			try
			{
				// Use /shelveset: parameter (supported on all tf.exe versions).
				// /version:S is not supported by all installations.
				var psi = new ProcessStartInfo
				{
					FileName               = _tfExePath,
					Arguments              = $"view \"{sourceServerPath}\" /shelveset:\"{shelvesetSpec}\" /noprompt",
					RedirectStandardOutput = true,
					RedirectStandardError  = true,
					UseShellExecute        = false,
					CreateNoWindow         = true,
					WorkingDirectory       = workingDir ?? Directory.GetCurrentDirectory()
				};

				using (var process = Process.Start(psi))
				{
					// Read stderr asynchronously to prevent deadlock
					var stderrTask = process.StandardError.ReadToEndAsync();

					// Read stdout as raw bytes (binary-safe)
					byte[] content;
					using (var ms = new MemoryStream())
					{
						process.StandardOutput.BaseStream.CopyTo(ms);
						content = ms.ToArray();
					}

					process.WaitForExit();
					string stderr = stderrTask.Result;

					if (process.ExitCode != 0)
					{
						Console.Error.WriteLine($"  tf view failed (exit {process.ExitCode}): {stderr.Trim()}");
						return false;
					}

					// Ensure target directory exists
					string dir = Path.GetDirectoryName(outputPath);
					if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
						Directory.CreateDirectory(dir);

					File.WriteAllBytes(outputPath, content);
					return true;
				}
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"  Exception fetching file content: {ex.Message}");
				return false;
			}
		}

		// ── Path mapping ─────────────────────────────────────────────────────────────

		private static string MapServerPath(string serverPath, string sourceBranch, string targetBranch)
		{
			if (serverPath.StartsWith(sourceBranch + "/", StringComparison.OrdinalIgnoreCase))
				return targetBranch + serverPath.Substring(sourceBranch.Length);

			if (serverPath.Equals(sourceBranch, StringComparison.OrdinalIgnoreCase))
				return targetBranch;

			return serverPath; // outside known mapping – return unchanged
		}

		// ── tf.exe infrastructure ────────────────────────────────────────────────────

		private static TfCommandResult RunTf(string arguments, string workingDir = null)
		{
			try
			{
				var psi = new ProcessStartInfo
				{
					FileName               = _tfExePath,
					Arguments              = arguments,
					RedirectStandardOutput = true,
					RedirectStandardError  = true,
					UseShellExecute        = false,
					CreateNoWindow         = true,
					WorkingDirectory       = workingDir ?? Directory.GetCurrentDirectory()
				};

				using (var process = Process.Start(psi))
				{
					string stdout = process.StandardOutput.ReadToEnd();
					string stderr = process.StandardError.ReadToEnd();
					process.WaitForExit();

					string output = string.IsNullOrWhiteSpace(stderr) ? stdout : stdout + "\n" + stderr;
					return new TfCommandResult(process.ExitCode == 0, process.ExitCode, output.Trim());
				}
			}
			catch (Exception ex)
			{
				return new TfCommandResult(false, -1, ex.Message);
			}
		}

		private static string FindTfExe()
		{
			// Check PATH first
			string tfOnPath = FindOnPath("tf.exe");
			if (tfOnPath != null) return tfOnPath;

			// Well-known install locations (newest first)
			string[] candidates =
			{
				// VS 2022
				@"C:\Program Files\Microsoft Visual Studio\2022\Enterprise\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe",
				@"C:\Program Files\Microsoft Visual Studio\2022\Professional\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe",
				@"C:\Program Files\Microsoft Visual Studio\2022\Community\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe",
				// VS 2019
				@"C:\Program Files (x86)\Microsoft Visual Studio\2019\Enterprise\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe",
				@"C:\Program Files (x86)\Microsoft Visual Studio\2019\Professional\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe",
				@"C:\Program Files (x86)\Microsoft Visual Studio\2019\Community\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe",
				// VS 2017
				@"C:\Program Files (x86)\Microsoft Visual Studio\2017\Enterprise\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe",
				@"C:\Program Files (x86)\Microsoft Visual Studio\2017\Professional\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe",
				@"C:\Program Files (x86)\Microsoft Visual Studio\2017\Community\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe",
				// VS 2015 / 2013
				@"C:\Program Files (x86)\Microsoft Visual Studio 14.0\Common7\IDE\TF.exe",
				@"C:\Program Files (x86)\Microsoft Visual Studio 12.0\Common7\IDE\TF.exe",
			};

			return candidates.FirstOrDefault(File.Exists);
		}

		private static string FindOnPath(string exe)
		{
			string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
			foreach (string dir in pathEnv.Split(';'))
			{
				try
				{
					string full = Path.Combine(dir.Trim(), exe);
					if (File.Exists(full)) return full;
				}
				catch { /* malformed PATH entry */ }
			}
			return null;
		}

		// ── Usage ────────────────────────────────────────────────────────────────────

		private static void PrintUsage()
		{
			Console.WriteLine("Usage:");
			Console.WriteLine("  MergeShelveSet <shelvesetName> <sourceBranch> <targetBranch> [options]");
			Console.WriteLine();
			Console.WriteLine("Arguments:");
			Console.WriteLine("  shelvesetName   Name of the shelveset to migrate");
			Console.WriteLine("  sourceBranch    TFS server path of the source branch  (e.g. $/Project/Dev)");
			Console.WriteLine("  targetBranch    TFS server path of the target branch  (e.g. $/Project/Main)");
			Console.WriteLine();
			Console.WriteLine("Options:");
			Console.WriteLine("  /owner:<user>         Shelveset owner (default: current user)");
			Console.WriteLine("  /newshelve:<name>     After applying, create a new shelveset with this name");
			Console.WriteLine("                        in the target workspace");
			Console.WriteLine("  /tf:<path>            Full path to tf.exe (auto-detected if omitted)");
			Console.WriteLine("  /dryrun               Show what would be done without making any changes");
			Console.WriteLine("  /noprompt             Skip the confirmation prompt");
			Console.WriteLine();
			Console.WriteLine("Examples:");
			Console.WriteLine("  MergeShelveSet MyFix $/Project/Dev $/Project/Main");
			Console.WriteLine("  MergeShelveSet MyFix $/Project/Dev $/Project/Main /owner:DOMAIN\\user /newshelve:MyFix_Main");
			Console.WriteLine("  MergeShelveSet MyFix $/Project/Dev $/Project/Main /dryrun");
			Console.WriteLine();
			Console.WriteLine("Notes:");
			Console.WriteLine("  - Run this tool from a directory that is mapped in your TFS workspace.");
			Console.WriteLine("  - Both the source and target branches must be mapped in your workspace.");
			Console.WriteLine("  - The tool checks out / adds / deletes files in the TARGET workspace.");
			Console.WriteLine("  - Review the pending changes before checking in or creating the shelveset.");
		}
	}

	internal class ShelvedChange
	{
		public string ServerPath { get; set; }
		public string ChangeType { get; set; }
		public string LocalPath  { get; set; }

		public override string ToString() => $"{ChangeType,-12} {ServerPath}";
	}

	internal class TfCommandResult
	{
		public TfCommandResult(bool success, int exitCode, string output)
		{
			Success  = success;
			ExitCode = exitCode;
			Output   = output;
		}

		public bool   Success  { get; }
		public int    ExitCode { get; }
		public string Output   { get; }
	}
}
