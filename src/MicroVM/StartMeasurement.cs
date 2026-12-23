using System.Diagnostics;

namespace MicroVM;

/// <summary>
/// Times one VM start, from its creation to <see cref="Succeeded"/> or <see cref="Failed"/>. The calls in between end
/// one phase and begin the next.
/// </summary>
internal sealed class StartMeasurement(ImageRef image)
{
    internal const string ImagePhase = "image";
    internal const string CreatePhase = "create";
    internal const string BootPhase = "boot";
    internal const string MainProcessPhase = "main_process";

    readonly long _began = Stopwatch.GetTimestamp();
    long _phaseBegan = Stopwatch.GetTimestamp();
    string _phase = ImagePhase;
    bool? _converted;

    public void ImageReady(bool converted)
    {
        _converted = converted;
        NextPhase(CreatePhase);
    }

    public void VmCreated() => NextPhase(BootPhase);

    /// <summary>Only when there is a main process to start.</summary>
    public void AgentReady() => NextPhase(MainProcessPhase);

    public void Succeeded() => End(errorType: null);

    public void Failed(Exception e)
    {
        // Options rejected before any work: a mistake in the caller's code, not a VM that failed to start.
        if (e is ArgumentException && _phase == ImagePhase)
            return;
        End(VmMetrics.ErrorType(e));
    }

    void NextPhase(string next)
    {
        EndPhase(errorType: null);
        _phase = next;
        _phaseBegan = Stopwatch.GetTimestamp();
    }

    void EndPhase(string? errorType) =>
        VmMetrics.StartPhaseEnded(Stopwatch.GetElapsedTime(_phaseBegan), _phase, errorType);

    void End(string? errorType)
    {
        EndPhase(errorType);
        TagList tags = [];
        if (ImageNameWithoutTag(image) is { } name)
            tags.Add("container.image.name", name);
        if (_converted is { } converted)
            tags.Add("microvm.image.converted", converted);
        VmMetrics.AddErrorType(ref tags, errorType);
        VmMetrics.VmStarted(Stopwatch.GetElapsedTime(_began), tags);
    }

    /// <summary>
    /// Registry and repository, as in "docker.io/library/nginx". null for an archive, whose path says nothing useful
    /// and may be private, and for a name that isn't valid.
    /// </summary>
    static string? ImageNameWithoutTag(ImageRef image)
    {
        if (image.IsArchive)
            return null;
        try
        {
            ImageName name = ImageName.Parse(image.Value);
            return $"{name.Registry}/{name.Repository}";
        }
        catch (ImagePipelineException)
        {
            return null;
        }
    }
}
