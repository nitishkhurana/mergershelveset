using System;
using System.Collections.Generic;
using System.Text;

namespace MergeShelveSet
{
	internal class MergeResult
	{
		public bool     HasConflicts        { get; set; }
		public bool     FellBackToOverwrite { get; set; }
		public int      ConflictCount       { get; set; }
		public string[] Lines               { get; set; }
	}

	/// <summary>
	/// LCS-based three-way text merge. Produces Git-style conflict markers when hunks cannot
	/// be auto-resolved. Binary files and files exceeding the line cap fall back to overwrite.
	/// </summary>
	internal static class ThreeWayMerger
	{
		// Files larger than this cap fall back to overwrite to avoid O(n²) LCS memory
		private const int MaxLinesForMerge = 5000;

		public static MergeResult Merge(
			string[] baseLines,
			string[] oursLines,    // current target-branch content
			string[] theirsLines,  // shelved content
			string   oursLabel   = "Target",
			string   theirsLabel = "Shelved")
		{
			if (baseLines.Length   > MaxLinesForMerge ||
			    oursLines.Length   > MaxLinesForMerge ||
			    theirsLines.Length > MaxLinesForMerge)
				return new MergeResult { FellBackToOverwrite = true };

			var ourHunks   = DiffToHunks(baseLines, oursLines);
			var theirHunks = DiffToHunks(baseLines, theirsLines);

			var merged    = new List<string>();
			int conflicts = 0;
			int bi = 0, oi = 0, ti = 0;

			while (true)
			{
				int ourNext   = oi < ourHunks.Count   ? ourHunks[oi].BaseStart   : int.MaxValue;
				int theirNext = ti < theirHunks.Count ? theirHunks[ti].BaseStart : int.MaxValue;
				int equalEnd  = Math.Min(Math.Min(ourNext, theirNext), baseLines.Length);

				for (int i = bi; i < equalEnd; i++)
					merged.Add(baseLines[i]);
				bi = equalEnd;

				if (bi >= baseLines.Length && oi >= ourHunks.Count && ti >= theirHunks.Count)
					break;

				// Collect all overlapping/adjacent hunks from both sides, then expand until stable
				var oGroup = Collect(ourHunks,   ref oi, bi);
				var tGroup = Collect(theirHunks, ref ti, bi);

				bool expanded;
				do
				{
					expanded = false;
					int re = Math.Max(
						oGroup.Count > 0 ? oGroup[oGroup.Count - 1].BaseEnd : bi,
						tGroup.Count > 0 ? tGroup[tGroup.Count - 1].BaseEnd : bi);
					while (oi < ourHunks.Count   && ourHunks[oi].BaseStart   < re)
					{ oGroup.Add(ourHunks[oi++]);   expanded = true; }
					while (ti < theirHunks.Count && theirHunks[ti].BaseStart < re)
					{ tGroup.Add(theirHunks[ti++]); expanded = true; }
				}
				while (expanded);

				int regionEnd = Math.Max(
					oGroup.Count > 0 ? oGroup[oGroup.Count - 1].BaseEnd : bi,
					tGroup.Count > 0 ? tGroup[tGroup.Count - 1].BaseEnd : bi);

				if (oGroup.Count == 0 && tGroup.Count == 0)
				{
					if (bi < baseLines.Length) merged.Add(baseLines[bi++]);
					continue;
				}

				string[] baseChunk = Slice(baseLines, bi, regionEnd);
				string[] ourNew    = Reconstruct(oGroup, baseLines, bi, regionEnd);
				string[] theirNew  = Reconstruct(tGroup, baseLines, bi, regionEnd);

				bool ourChanged   = !SeqEqual(ourNew,   baseChunk);
				bool theirChanged = !SeqEqual(theirNew, baseChunk);

				if (!ourChanged && !theirChanged)
					foreach (var l in baseChunk) merged.Add(l);
				else if (ourChanged && !theirChanged)
					foreach (var l in ourNew)    merged.Add(l);
				else if (!ourChanged && theirChanged)
					foreach (var l in theirNew)  merged.Add(l);
				else if (SeqEqual(ourNew, theirNew))
					foreach (var l in ourNew)    merged.Add(l);
				else
				{
					conflicts++;
					merged.Add($"<<<<<<< {oursLabel}");
					foreach (var l in ourNew)   merged.Add(l);
					merged.Add("=======");
					foreach (var l in theirNew) merged.Add(l);
					merged.Add($">>>>>>> {theirsLabel}");
				}

				bi = regionEnd;
			}

			return new MergeResult
			{
				HasConflicts  = conflicts > 0,
				ConflictCount = conflicts,
				Lines         = merged.ToArray()
			};
		}

		// ── Text helpers ─────────────────────────────────────────────────────────────

		public static bool IsBinary(byte[] data)
		{
			int limit = Math.Min(data.Length, 8192);
			for (int i = 0; i < limit; i++)
				if (data[i] == 0) return true;
			return false;
		}

		public static string[] ReadLines(byte[] data)
		{
			Encoding enc = DetectEncoding(data);
			int bom = BomLength(data);
			string text = enc.GetString(data, bom, data.Length - bom);
			return text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
		}

		public static string DetectLineEnding(byte[] data)
		{
			for (int i = 0; i < data.Length - 1; i++)
				if (data[i] == '\r' && data[i + 1] == '\n') return "\r\n";
			return "\n";
		}

		public static Encoding DetectEncoding(byte[] data)
		{
			if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
				return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
			if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
				return Encoding.Unicode;
			if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
				return Encoding.BigEndianUnicode;
			return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
		}

		private static int BomLength(byte[] data)
		{
			if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) return 3;
			if (data.Length >= 2 && (data[0] == 0xFF || data[0] == 0xFE)) return 2;
			return 0;
		}

		// ── Diff / hunk helpers ──────────────────────────────────────────────────────

		private struct DiffHunk
		{
			public int      BaseStart;
			public int      BaseEnd;
			public string[] NewLines;
		}

		private static List<DiffHunk> DiffToHunks(string[] baseLines, string[] newLines)
		{
			var edits = ComputeEdits(baseLines, newLines);
			var hunks = new List<DiffHunk>();
			int bi = 0, ni = 0, ei = 0;

			while (ei < edits.Count)
			{
				if (edits[ei] == '=') { bi++; ni++; ei++; continue; }

				int hunkStart  = bi;
				var newContent = new List<string>();
				while (ei < edits.Count && edits[ei] != '=')
				{
					if (edits[ei] == '-') bi++;
					else { newContent.Add(newLines[ni]); ni++; }
					ei++;
				}
				hunks.Add(new DiffHunk { BaseStart = hunkStart, BaseEnd = bi, NewLines = newContent.ToArray() });
			}
			return hunks;
		}

		/// <summary>LCS-based line diff. '=' equal, '-' delete from a, '+' insert from b.</summary>
		private static List<char> ComputeEdits(string[] a, string[] b)
		{
			int n = a.Length, m = b.Length;
			var dp = new int[n + 1, m + 1];
			for (int i = n - 1; i >= 0; i--)
				for (int j = m - 1; j >= 0; j--)
					dp[i, j] = string.Equals(a[i], b[j], StringComparison.Ordinal)
						? dp[i + 1, j + 1] + 1
						: Math.Max(dp[i + 1, j], dp[i, j + 1]);

			var result = new List<char>(n + m);
			int ai = 0, bi = 0;
			while (ai < n || bi < m)
			{
				if (ai < n && bi < m && string.Equals(a[ai], b[bi], StringComparison.Ordinal))
				{ result.Add('='); ai++; bi++; }
				else if (bi < m && (ai >= n || dp[ai, bi + 1] >= dp[ai + 1, bi]))
				{ result.Add('+'); bi++; }
				else
				{ result.Add('-'); ai++; }
			}
			return result;
		}

		private static List<DiffHunk> Collect(List<DiffHunk> hunks, ref int idx, int basePos)
		{
			var result = new List<DiffHunk>();
			while (idx < hunks.Count && hunks[idx].BaseStart <= basePos)
				result.Add(hunks[idx++]);
			return result;
		}

		private static string[] Reconstruct(List<DiffHunk> hunks, string[] baseLines, int start, int end)
		{
			if (hunks.Count == 0) return Slice(baseLines, start, end);
			var result = new List<string>();
			int pos = start;
			foreach (var h in hunks)
			{
				for (int i = pos; i < h.BaseStart; i++) result.Add(baseLines[i]);
				result.AddRange(h.NewLines);
				pos = h.BaseEnd;
			}
			for (int i = pos; i < end; i++) result.Add(baseLines[i]);
			return result.ToArray();
		}

		private static string[] Slice(string[] arr, int start, int end)
		{
			if (start >= end) return Array.Empty<string>();
			var r = new string[end - start];
			Array.Copy(arr, start, r, 0, r.Length);
			return r;
		}

		private static bool SeqEqual(string[] a, string[] b)
		{
			if (a.Length != b.Length) return false;
			for (int i = 0; i < a.Length; i++)
				if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
			return true;
		}
	}
}
