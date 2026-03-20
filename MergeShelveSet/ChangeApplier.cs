using System;
using System.IO;
using System.Text;

namespace MergeShelveSet
{
	/// <summary>
	/// Applies a single shelved change to the target workspace.
	/// Edits are three-way merged where possible; binary files and new files are overwritten.
	/// </summary>
	internal class ChangeApplier
	{
		private readonly TfRunner _tf;

		public ChangeApplier(TfRunner tf)
		{
			_tf = tf;
		}

		public ApplyResult Apply(ShelvedChange change, string targetLocalPath,
			string shelvesetSpec, string workingDir)
		{
			string ct = change.ChangeType.ToLowerInvariant();

			if (ct.Contains("delete"))
				return ApplyDelete(targetLocalPath, workingDir);

			if (ct.Contains("rename"))
				Console.WriteLine("  NOTE: Rename changes are applied as an edit of the target path. " +
					"You may need to manually handle the old-path deletion.");

			bool isAdd = ct.Contains("add") || !File.Exists(targetLocalPath);

			return isAdd
				? ApplyAdd(change.ServerPath, shelvesetSpec, targetLocalPath, workingDir)
				: ApplyEdit(change.ServerPath, shelvesetSpec, targetLocalPath, workingDir);
		}

		private ApplyResult ApplyDelete(string targetLocalPath, string workingDir)
		{
			if (!File.Exists(targetLocalPath) && !Directory.Exists(targetLocalPath))
			{
				Console.Error.WriteLine($"  Skipping delete – target does not exist locally: {targetLocalPath}");
				return new ApplyResult { Success = true }; // not a fatal error
			}
			var r = _tf.Run($"delete \"{targetLocalPath}\" /noprompt", workingDir);
			return new ApplyResult { Success = r.Success };
		}

		private ApplyResult ApplyAdd(string sourceServerPath, string shelvesetSpec,
			string targetLocalPath, string workingDir)
		{
			byte[] shelvedBytes = _tf.FetchFileBytes(sourceServerPath, shelvesetSpec, workingDir);
			if (shelvedBytes == null)
				return new ApplyResult { Success = false };

			string dir = Path.GetDirectoryName(targetLocalPath);
			if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
				Directory.CreateDirectory(dir);

			File.WriteAllBytes(targetLocalPath, shelvedBytes);

			var add = _tf.Run($"add \"{targetLocalPath}\" /noprompt", workingDir);
			if (!add.Success)
				Console.Error.WriteLine($"  Warning: 'tf add' returned non-zero: {add.Output}");

			return new ApplyResult { Success = true };
		}

		private ApplyResult ApplyEdit(string sourceServerPath, string shelvesetSpec,
			string targetLocalPath, string workingDir)
		{
			// Check out the target file before modifying it
			var co = _tf.Run($"checkout \"{targetLocalPath}\" /noprompt", workingDir);
			if (!co.Success)
			{
				co = _tf.Run($"edit \"{targetLocalPath}\" /noprompt", workingDir);
				if (!co.Success)
				{
					Console.Error.WriteLine($"  Could not check out file: {co.Output}");
					return new ApplyResult { Success = false };
				}
			}

			byte[] shelvedBytes = _tf.FetchFileBytes(sourceServerPath, shelvesetSpec, workingDir);
			if (shelvedBytes == null)
				return new ApplyResult { Success = false };

			byte[] baseBytes   = _tf.FetchFileBytes(sourceServerPath, null, workingDir);
			byte[] targetBytes = File.ReadAllBytes(targetLocalPath);

			bool canMerge = baseBytes != null &&
			                !ThreeWayMerger.IsBinary(baseBytes) &&
			                !ThreeWayMerger.IsBinary(shelvedBytes) &&
			                !ThreeWayMerger.IsBinary(targetBytes);

			if (!canMerge)
			{
				if (ThreeWayMerger.IsBinary(shelvedBytes) || ThreeWayMerger.IsBinary(targetBytes))
					Console.WriteLine("  Binary file – overwriting with shelved content.");
				else
					Console.WriteLine("  Could not fetch base version – overwriting with shelved content.");

				File.WriteAllBytes(targetLocalPath, shelvedBytes);
				return new ApplyResult { Success = true };
			}

			var mergeResult = ThreeWayMerger.Merge(
				ThreeWayMerger.ReadLines(baseBytes),
				ThreeWayMerger.ReadLines(targetBytes),   // ours  = current target branch
				ThreeWayMerger.ReadLines(shelvedBytes),  // theirs = shelved changes
				"Target", "Shelved");

			if (mergeResult.FellBackToOverwrite)
			{
				Console.WriteLine("  File too large for auto-merge; overwriting with shelved content.");
				File.WriteAllBytes(targetLocalPath, shelvedBytes);
				return new ApplyResult { Success = true };
			}

			string lineEnding = ThreeWayMerger.DetectLineEnding(targetBytes);
			Encoding encoding = ThreeWayMerger.DetectEncoding(targetBytes);
			File.WriteAllText(targetLocalPath, string.Join(lineEnding, mergeResult.Lines), encoding);

			if (mergeResult.HasConflicts)
				Console.WriteLine($"  Auto-merge produced {mergeResult.ConflictCount} conflict(s).");
			else
				Console.WriteLine("  Auto-merged cleanly.");

			return new ApplyResult { Success = true, ConflictCount = mergeResult.ConflictCount };
		}
	}
}
