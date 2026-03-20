using System;
using System.IO;
using System.Text.RegularExpressions;

namespace MergeShelveSet
{
	/// <summary>
	/// Resolves workspace mappings and translates between TFS server paths and local paths.
	/// </summary>
	internal class WorkspaceMapper
	{
		private readonly TfRunner _tf;

		public WorkspaceMapper(TfRunner tf)
		{
			_tf = tf;
		}

		/// <summary>
		/// Returns the local root folder mapped to <paramref name="serverBranchPath"/>,
		/// e.g. "$/Project/BranchB" → "D:\workspace\BranchB". Returns null if not found.
		/// </summary>
		public string GetLocalRoot(string serverBranchPath)
		{
			var result = _tf.Run($"workfold \"{serverBranchPath}\" /noprompt");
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
		/// Converts a target-branch server path to an absolute local path using the known workspace root.
		/// </summary>
		public string ToLocalPath(string serverPath, string targetBranch, string localRoot)
		{
			string relPath = serverPath.Substring(targetBranch.Length).TrimStart('/').Replace('/', '\\');
			return Path.Combine(localRoot, relPath);
		}

		/// <summary>
		/// Replaces the source-branch prefix in <paramref name="serverPath"/> with the target-branch prefix.
		/// </summary>
		public string MapServerPath(string serverPath, string sourceBranch, string targetBranch)
		{
			if (serverPath.StartsWith(sourceBranch + "/", StringComparison.OrdinalIgnoreCase))
				return targetBranch + serverPath.Substring(sourceBranch.Length);

			if (serverPath.Equals(sourceBranch, StringComparison.OrdinalIgnoreCase))
				return targetBranch;

			return serverPath; // outside known mapping – return unchanged
		}
	}
}
