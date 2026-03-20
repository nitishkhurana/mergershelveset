using System;

namespace MergeShelveSet
{
	internal class CommandLineOptions
	{
		public string ShelvesetName    { get; private set; }
		public string SourceBranch     { get; private set; }
		public string TargetBranch     { get; private set; }
		public string Owner            { get; private set; }
		public string NewShelvesetName { get; private set; }
		public string TfExePath        { get; private set; }
		public bool   DryRun           { get; private set; }
		public bool   NoPrompt         { get; private set; }

		public string ShelvesetSpec =>
			Owner != null ? $"{ShelvesetName};{Owner}" : ShelvesetName;

		public static bool TryParse(string[] args, out CommandLineOptions options, out string error)
		{
			options = null;
			error   = null;

			if (args.Length < 3)
			{
				error = "At least 3 arguments are required.";
				return false;
			}

			var o = new CommandLineOptions
			{
				ShelvesetName = args[0],
				SourceBranch  = args[1].TrimEnd('/'),
				TargetBranch  = args[2].TrimEnd('/')
			};

			for (int i = 3; i < args.Length; i++)
			{
				if (args[i].StartsWith("/owner:", StringComparison.OrdinalIgnoreCase))
					o.Owner = args[i].Substring(7);
				else if (args[i].StartsWith("/newshelve:", StringComparison.OrdinalIgnoreCase))
					o.NewShelvesetName = args[i].Substring(11);
				else if (args[i].StartsWith("/tf:", StringComparison.OrdinalIgnoreCase))
					o.TfExePath = args[i].Substring(4);
				else if (args[i].Equals("/dryrun", StringComparison.OrdinalIgnoreCase))
					o.DryRun = true;
				else if (args[i].Equals("/noprompt", StringComparison.OrdinalIgnoreCase))
					o.NoPrompt = true;
			}

			options = o;
			return true;
		}
	}
}
