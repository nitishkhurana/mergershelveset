namespace MergeShelveSet
{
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

	internal struct ApplyResult
	{
		public bool Success;
		public int  ConflictCount;
	}
}
