namespace Library.Skopeo.Exceptions;

/// <summary>
///   skopeo exited with an error other than a missing image, e.g. a network
///   failure, a full disk or a rate limit.
/// </summary>
public class SkopeoCommandException : SkopeoException {
  public SkopeoCommandException(string message) : base(message) {
  }
}