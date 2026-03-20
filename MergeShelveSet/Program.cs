using System;
using System.IO;

namespace MergeShelveSet
{
	internal static class Program
	{
		private static int Main(string[] args)
		{
			Console.WriteLine("MergeShelveSet - Migrate a TFS shelveset to another branch");
			Console.WriteLine();

			if (!CommandLineOptions.TryParse(args, out var opts, out string parseError))
			{
				if (parseError != null) Console.Error.WriteLine($"ERROR: {parseError}");
				PrintUsage();
				return 1;
			}

			string tfExePath = TfRunner.FindTfExe(opts.TfExePath);
			if (tfExePath == null)
			{
				Console.Error.WriteLine("ERROR: Could not find tf.exe. Use /tf:<path> to specify the full path.");
				return 1;
			}

			var tf      = new TfRunner(tfExePath);
			var reader  = new ShelvesetReader(tf);
			var mapper  = new WorkspaceMapper(tf);
			var applier = new ChangeApplier(tf);

			Console.WriteLine($"Shelveset : {opts.ShelvesetSpec}");
			Console.WriteLine($"Source    : {opts.SourceBranch}");
			Console.WriteLine($"Target    : {opts.TargetBranch}");
			Console.WriteLine($"TF.exe    : {tfExePath}");
			Console.WriteLine($"Dry Run   : {opts.DryRun}");
			Console.WriteLine();

			// ── Step 1: list files in the shelveset ─────────────────────────────────
			var changes = reader.GetChanges(opts.ShelvesetSpec, opts.SourceBranch);
			if (changes == null)
			{
				Console.Error.WriteLine("ERROR: Failed to retrieve shelveset changes. " +
					"Make sure you are running from inside a mapped TFS workspace.");
				return 1;
			}

			if (changes.Count == 0)
			{
				Console.Error.WriteLine($"No changes found in shelveset '{opts.ShelvesetSpec}' " +
					$"under source branch '{opts.SourceBranch}'.");
				return 1;
			}

			Console.WriteLine($"Found {changes.Count} change(s):");
			foreach (var c in changes)
				Console.WriteLine($"  {c.ChangeType,-12} {c.ServerPath}");
			Console.WriteLine();

			// ── Step 2: resolve local-workspace root for the target branch ──────────
			string targetWorkspaceRoot = mapper.GetLocalRoot(opts.TargetBranch);
			if (targetWorkspaceRoot == null)
			{
				Console.Error.WriteLine($"ERROR: Could not find a local workspace mapping for '{opts.TargetBranch}'.");
				Console.Error.WriteLine("Make sure the target branch is mapped in your TFS workspace " +
					"and run this tool from within that workspace.");
				return 1;
			}
			Console.WriteLine($"Target workspace root: {targetWorkspaceRoot}");
			Console.WriteLine();

			if (!opts.NoPrompt && !opts.DryRun)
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
			int errorCount    = 0;
			int conflictCount = 0;
			string workingDir = Directory.GetCurrentDirectory();

			foreach (var change in changes)
			{
				string targetServerPath = mapper.MapServerPath(change.ServerPath, opts.SourceBranch, opts.TargetBranch);
				string targetLocalPath  = mapper.ToLocalPath(targetServerPath, opts.TargetBranch, targetWorkspaceRoot);

				Console.WriteLine($"[{change.ChangeType}]");
				Console.WriteLine($"  {change.ServerPath}");
				Console.WriteLine($"  -> {targetServerPath}");
				if (!opts.DryRun)
					Console.WriteLine($"  Local: {targetLocalPath}");

				if (!opts.DryRun)
				{
					var ar = applier.Apply(change, targetLocalPath, opts.ShelvesetSpec, workingDir);
					if (!ar.Success)
					{
						Console.Error.WriteLine("  ERROR applying this change.");
						errorCount++;
					}
					else
					{
						if (ar.ConflictCount > 0)
							Console.WriteLine($"  MERGED with {ar.ConflictCount} conflict(s) – resolve <<<<<<< markers before checking in.");
						else
							Console.WriteLine("  OK");
						conflictCount += ar.ConflictCount;
					}
				}
				Console.WriteLine();
			}

			if (opts.DryRun)
			{
				Console.WriteLine("Dry run complete – no changes were made.");
				return 0;
			}

			// ── Step 4 (optional): create a new shelveset in the target branch ──────
			if (opts.NewShelvesetName != null)
			{
				if (errorCount > 0)
				{
					Console.Error.WriteLine($"Skipping shelveset creation because {errorCount} error(s) occurred.");
				}
				else
				{
					Console.WriteLine($"Creating shelveset '{opts.NewShelvesetName}' ...");
					var result = tf.Run(
						$"shelve /replace /recursive /noprompt \"{opts.NewShelvesetName}\"",
						targetWorkspaceRoot);
					if (!result.Success)
					{
						Console.Error.WriteLine($"ERROR creating shelveset: {result.Output}");
						errorCount++;
					}
					else
					{
						Console.WriteLine($"Shelveset '{opts.NewShelvesetName}' created.");
					}
				}
			}

			Console.WriteLine();
			if (errorCount == 0 && conflictCount == 0)
				Console.WriteLine("Done. All changes applied and merged cleanly.");
			else if (errorCount == 0)
				Console.WriteLine($"Done. {conflictCount} file(s) have merge conflicts – search for <<<<<<< markers and resolve before checking in.");
			else
				Console.WriteLine($"Done with {errorCount} error(s) and {conflictCount} conflict(s). Review the output above.");

			return (errorCount > 0 || conflictCount > 0) ? 1 : 0;
		}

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
			Console.WriteLine("  - Edits are THREE-WAY MERGED: base (source tip) + current target + shelved.");
			Console.WriteLine("  - Binary files and files >5000 lines are overwritten rather than merged.");
			Console.WriteLine("  - Files with conflicts will contain <<<<<<< / ======= / >>>>>>> markers.");
			Console.WriteLine("  - Resolve all conflict markers before checking in.");
		}
	}
}

