using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace MergeShelveSet
{
	/// <summary>
	/// Queries TFS for the changes in a shelveset and parses the tf status output.
	/// </summary>
	internal class ShelvesetReader
	{
		private readonly TfRunner _tf;

		public ShelvesetReader(TfRunner tf)
		{
			_tf = tf;
		}

		/// <summary>
		/// Returns all changed files in <paramref name="shelvesetSpec"/> that live under
		/// <paramref name="sourceBranch"/>, or null if the query itself failed.
		/// </summary>
		public List<ShelvedChange> GetChanges(string shelvesetSpec, string sourceBranch)
		{
			var result = _tf.Run(
				$"status /shelveset:\"{shelvesetSpec}\" /format:detailed /recursive /noprompt");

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
					if (colonIdx > 0 && !line.Substring(0, colonIdx).Contains(" "))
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
	}
}
