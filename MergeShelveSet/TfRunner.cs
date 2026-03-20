using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace MergeShelveSet
{
	/// <summary>
	/// Wraps tf.exe process execution. Knows nothing about shelvesets or branch logic.
	/// </summary>
	internal class TfRunner
	{
		private readonly string _tfExePath;

		public TfRunner(string tfExePath)
		{
			_tfExePath = tfExePath;
		}

		/// <summary>
		/// Locates tf.exe from an optional override path, then PATH, then well-known VS install locations.
		/// </summary>
		public static string FindTfExe(string overridePath = null)
		{
			if (overridePath != null) return overridePath;

			string tfOnPath = FindOnPath("tf.exe");
			if (tfOnPath != null) return tfOnPath;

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

		/// <summary>
		/// Runs a tf.exe command and returns the result.
		/// </summary>
		public TfCommandResult Run(string arguments, string workingDir = null)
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

		/// <summary>
		/// Retrieves raw bytes for a TFS server file.
		/// Pass <paramref name="shelvesetSpec"/> to get the shelved version; null for the tip version.
		/// Returns null on failure.
		/// </summary>
		public byte[] FetchFileBytes(string serverPath, string shelvesetSpec, string workingDir)
		{
			string arguments = shelvesetSpec != null
				? $"view \"{serverPath}\" /shelveset:\"{shelvesetSpec}\" /noprompt"
				: $"view \"{serverPath}\" /noprompt";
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
					var stderrTask = process.StandardError.ReadToEndAsync();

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
						return null;
					}

					return content;
				}
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"  Exception fetching content: {ex.Message}");
				return null;
			}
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
	}
}
