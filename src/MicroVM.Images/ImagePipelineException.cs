namespace MicroVM.Images;

/// <summary>An image could not be fetched, read or converted. Wrapped in the public ImageException.</summary>
internal class ImagePipelineException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>
/// The registry can't be reached or is temporarily unable to serve (429 rate limit, a 5xx error, a lost connection).
/// A cached tag may be used instead.
/// </summary>
internal sealed class RegistryUnavailableException(string message, Exception? inner = null)
    : ImagePipelineException(message, inner);
