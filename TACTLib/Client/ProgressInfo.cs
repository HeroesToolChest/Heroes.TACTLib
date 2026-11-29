namespace TACTLib.Client;

/// <summary>
/// The progress of a stage of loading a storage.
/// </summary>
/// <param name="Percentage">How much of the stage is done, from 0 to 100.</param>
/// <param name="Message">What the stage is doing, e.g. <c>Loading "encoding"...</c>.</param>
/// <param name="Stage">The stage.</param>
public record ProgressInfo(int Percentage, string Message, ProgressStage Stage);
