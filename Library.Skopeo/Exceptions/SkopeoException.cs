namespace Library.Skopeo.Exceptions;

/// <summary>A skopeo command failed.</summary>
public abstract class SkopeoException : Exception {
  protected SkopeoException(string message) : base(message) {
  }
}