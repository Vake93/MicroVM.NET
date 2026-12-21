namespace MicroVM.Images;

/// <summary>An image could not be fetched, read or converted. Wrapped in the public ImageException.</summary>
internal sealed class ImagePipelineException(string message, Exception? inner = null) : Exception(message, inner);
