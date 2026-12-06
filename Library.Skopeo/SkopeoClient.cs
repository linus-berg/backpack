using System.Security.Cryptography;
using System.Text;
using CliWrap;
using Core.Kernel;
using Core.Kernel.Extensions;
using Library.Skopeo.Exceptions;
using Library.Skopeo.Models;
using Microsoft.Extensions.Logging;

namespace Library.Skopeo;

public class SkopeoClient {
  private readonly ILogger<SkopeoClient> logger_;

  public SkopeoClient(ILogger<SkopeoClient> logger) {
    logger_ = logger;
  }

  public async Task<bool> CopyToRegistry(string remote_image) {
    Image image = new(remote_image);
    string? registry =
      Configuration.GetBackpackVariable(
        CoreVariables.BP_COLLECTOR_CONTAINER_REGISTRY
      );

    string internal_image = $"docker://{registry}/{image.Repository}";
    StringBuilder std_out = new();
    StringBuilder std_err = new();
    Command cmd = Cli.Wrap("skopeo")
                     .WithArguments(
                       args => {
                         args.Add("copy");
                         args.Add("--dest-tls-verify=false");
                         args.Add(image.Uri);
                         args.Add(internal_image);
                       }
                     )
                     .WithStandardOutputPipe(
                       PipeTarget.ToStringBuilder(std_out)
                     )
                     .WithStandardErrorPipe(
                       PipeTarget.ToStringBuilder(std_err)
                     );
    logger_.LogInformation("Pull> {ImageUri}=>{InternalImage}", image.Uri, internal_image);
    try {
      CommandResult result =
        await cmd.ExecuteAsync();
    } catch (Exception) {
      logger_.LogError("{Error}", std_err.ToString());
      throw;
    }

    return true;
  }

  /// <summary>
  ///   The digest of the manifest (or index) a reference points to, as the
  ///   registry serves it. The registry's TLS certificate is verified.
  /// </summary>
  /// <param name="reference">The image.</param>
  /// <param name="token">Cancels the lookup.</param>
  /// <returns>The digest, <c>sha256:&lt;hex&gt;</c>.</returns>
  /// <exception cref="SkopeoImageMissingException">
  ///   The registry has no such image.
  /// </exception>
  /// <exception cref="SkopeoCommandException">skopeo failed otherwise.</exception>
  public async Task<string> GetDigest(ImageReference reference,
                                      CancellationToken token = default) {
    using MemoryStream std_out = new();
    StringBuilder std_err = new();
    Command cmd = Cli.Wrap("skopeo")
                     .WithArguments(
                       args => {
                         args.Add("inspect");
                         args.Add("--raw");
                         args.Add(reference.Source);
                       }
                     )
                     .WithStandardOutputPipe(PipeTarget.ToStream(std_out))
                     .WithStandardErrorPipe(PipeTarget.ToStringBuilder(std_err))
                     .WithValidation(CommandResultValidation.None);
    CommandResult result = await cmd.ExecuteAsync(token);
    if (result.ExitCode != 0) {
      throw Failure("inspect", reference, result.ExitCode, std_err);
    }

    /* The raw output is the manifest byte for byte, so its hash is the
       registry's digest. */
    return "sha256:" +
           Convert.ToHexString(SHA256.HashData(std_out.ToArray()))
                  .ToLowerInvariant();
  }

  /// <summary>
  ///   Copies an image with every platform, keeping the registry's manifests
  ///   and blobs byte for byte, into a new <c>dir:</c> directory.
  /// </summary>
  /// <param name="reference">The image.</param>
  /// <param name="dir">Destination; must not exist yet.</param>
  /// <param name="temp_dir">Where skopeo puts temporary files.</param>
  /// <param name="token">Cancels the copy (skopeo is stopped).</param>
  /// <exception cref="SkopeoImageMissingException">
  ///   The registry has no such image.
  /// </exception>
  /// <exception cref="SkopeoCommandException">
  ///   skopeo failed otherwise. Whatever it wrote is incomplete.
  /// </exception>
  public async Task CopyToDirectory(ImageReference reference, string dir,
                                    string temp_dir,
                                    CancellationToken token = default) {
    StringBuilder std_err = new();
    Command cmd = Cli.Wrap("skopeo")
                     .WithArguments(
                       args => {
                         args.Add("--tmpdir");
                         args.Add(temp_dir);
                         args.Add("copy");
                         /* Every platform and the index itself, unchanged. */
                         args.Add("--all");
                         args.Add("--preserve-digests");
                         args.Add("--quiet");
                         args.Add(reference.Source);
                         args.Add($"dir:{dir}");
                       }
                     )
                     .WithStandardErrorPipe(PipeTarget.ToStringBuilder(std_err))
                     .WithValidation(CommandResultValidation.None);
    logger_.LogInformation(
      "Pull> {Source} => dir:{Dir}",
      reference.Source,
      dir
    );
    CommandResult result = await cmd.ExecuteAsync(token);
    if (result.ExitCode != 0) {
      throw Failure("copy", reference, result.ExitCode, std_err);
    }
  }

  private static SkopeoException Failure(string command,
                                         ImageReference reference,
                                         int exit_code,
                                         StringBuilder std_err) {
    string error = std_err.ToString().Trim();
    string message =
      $"skopeo {command} {reference.Source} exited with {exit_code}: {error}";
    /* skopeo has no exit code for "not found"; the registry's answer is in
       the message. Docker Hub answers "denied" for repositories that do not
       exist. */
    if (error.Contains(
          "manifest unknown",
          StringComparison.OrdinalIgnoreCase
        ) ||
        error.Contains("name unknown", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
        error.Contains(
          "requested access to the resource is denied",
          StringComparison.OrdinalIgnoreCase
        )) {
      return new SkopeoImageMissingException(message);
    }

    return new SkopeoCommandException(message);
  }

  public async Task<SkopeoListTagsOutput?> GetTags(string image) {
    Command cmd = Cli.Wrap("skopeo")
                     .WithArguments(
                       args => {
                         args.Add("list-tags");
                         args.Add($"docker://{image}");
                       }
                     );
    SkopeoListTagsOutput? tags;
    try {
      tags = await cmd.ExecuteWithResult<SkopeoListTagsOutput>();
    } catch (Exception e) {
      logger_.LogError(e, "Skopeo Error");
      return null;
    }

    return tags;
  }

  public async Task<SkopeoManifest?> ImageExists(string input) {
    Image image = new(input);
    string? registry =
      Configuration.GetBackpackVariable(
        CoreVariables.BP_COLLECTOR_CONTAINER_REGISTRY
      );
    /* The internal target registry may be plain HTTP or self-signed. */
    return await GetManifest($"docker://{registry}/{image.Repository}");
  }

  private async Task<SkopeoManifest?> GetManifest(string image) {
    StringBuilder std_out = new();
    StringBuilder std_err = new();
    Command cmd = Cli.Wrap("skopeo")
                     .WithArguments(
                       args => {
                         args.Add("inspect");
                         args.Add("--tls-verify=false");
                         args.Add(image);
                       }
                     )
                     .WithStandardOutputPipe(
                       PipeTarget.ToStringBuilder(std_out)
                     )
                     .WithStandardErrorPipe(
                       PipeTarget.ToStringBuilder(std_err)
                     );
    SkopeoManifest? manifest;
    try {
      manifest = await cmd.ExecuteWithResult<SkopeoManifest>();
    } catch (Exception e) {
      logger_.LogError(e, "Skopeo exception");
      logger_.LogInformation("{StdOut}", std_out.ToString());
      logger_.LogInformation("{StdErr}", std_err.ToString());
      return null;
    }
    return manifest;
  }
}