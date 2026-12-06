namespace Library.Skopeo.Exceptions;

/// <summary>
///   The registry does not have the image (or does not let us see it).
/// </summary>
public class SkopeoImageMissingException : SkopeoException {
  public SkopeoImageMissingException(string message) : base(message) {
  }
}