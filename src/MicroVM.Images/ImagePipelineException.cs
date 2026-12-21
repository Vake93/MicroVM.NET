namespace MicroVM.Images;

/// <summary>An image could not be fetched, read or converted. Wrapped in the public ImageException.</summary>
internal class ImagePipelineException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>The registry is temporarily unable to serve (429 rate limit or a 5xx error). A cached tag may be used instead.</summary>
internal sealed class RegistryUnavailableException(string message)
    : ImagePipelineException(message);
