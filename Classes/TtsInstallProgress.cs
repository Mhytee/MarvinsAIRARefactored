
namespace MarvinsAIRARefactored.Classes;

public sealed class TtsInstallProgress
{
	public string Stage { get; set; } = string.Empty;
	public int Percent { get; set; }
	public string Message { get; set; } = string.Empty;
}
