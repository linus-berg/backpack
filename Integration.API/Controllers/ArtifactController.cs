using System.Security.Authentication;
using System.Security.Claims;
using Core.Infrastructure.Models;
using Core.Kernel;
using Core.Kernel.Exceptions;
using Core.Kernel.Messages;
using Core.Kernel.Models;
using Core.Services;
using Integration.API.Input;
using Integration.API.Jobs;
using Integration.API.Output;
using Integration.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ILogger = Serilog.ILogger;

namespace Integration.API.Controllers;

[Route("api/[controller]")]
[ApiController]
[Authorize]
public class ArtifactController : ControllerBase {
  private readonly IArtifactService aps_;
  private readonly ICoreDatabase database_;
  private readonly IEventService event_service_;
  private readonly JobStarter jobs_;
  private readonly ILogger log_;
  private readonly PreviewRoutingService router_;

  public ArtifactController(IArtifactService aps, ICoreDatabase database,
                            IEventService event_service,
                            PreviewRoutingService router,
                            ILogger log,
                            JobStarter jobs) {
    database_ = database;
    aps_ = aps;
    event_service_ = event_service;
    log_ = log.ForContext<ArtifactController>();
    router_ = router;
    jobs_ = jobs;
  }

  // GET: api/Artifact
  [HttpGet("all")]
  public async Task<IEnumerable<ArtifactSummary>> Get(
    [FromQuery] string processor,
    [FromQuery] bool only_roots) {
    IEnumerable<ArtifactSummary> artifacts =
      await database_.GetArtifactSummaries(processor, only_roots);
    return artifacts;
  }

  /// <summary>
  ///   Artifact counts of every processor in one response, counted by
  ///   MongoDB. Overviews use it instead of loading every processor's
  ///   artifact list just to count it.
  /// </summary>
  /// <returns>One entry per processor.</returns>
  // GET: api/Artifact/counts
  [HttpGet("counts")]
  public async Task<IEnumerable<ArtifactCountOutput>> GetCounts() {
    IEnumerable<Processor> processors = await database_.GetProcessors();
    return await Task.WhenAll(
             processors.Select(
               async processor => new ArtifactCountOutput {
                 processor = processor.id,
                 roots = await database_.CountArtifacts(processor.id),
                 total = await database_.CountArtifacts(processor.id, false)
               }
             )
           );
  }

  // GET: api/Artifact
  [HttpGet]
  public async Task<ActionResult<Artifact>> GetById(
    [FromQuery] string processor,
    [FromQuery] string id) {
    Artifact? artifact = await database_.GetArtifact(id, processor);
    if (artifact == null) {
      return NotFound("Artifact not found");
    }

    return Ok(artifact);
  }

  [HttpPost("preview")]
  public async Task<ActionResult<Artifact>> Preview([FromBody] ArtifactPreviewInput input) {
    // Explicitly address the processor's preview queue
    string routing_key = $"processor-{input.processor.ToLower()}-preview";

    ArtifactPreviewRequest req = new() {
      id = input.id,
      processor = input.processor,
      config = input.config
    };

    ArtifactPreviewResponse resp =
      await router_.GetDataDynamicallyAsync(routing_key, req);

    if (resp.artifact != null) {
      return Ok(resp.artifact);
    }

    return BadRequest(resp.error ?? "Failed to preview artifact");
  }

  // POST: api/Artifact
  [HttpPost]
  public async Task<ActionResult> Post([FromBody] ArtifactInput input) {
    ClaimsPrincipal u = HttpContext.User;
    if (u.Identity == null || string.IsNullOrEmpty(u.Identity.Name)) {
      throw new AuthenticationException("Unauthenticated user.");
    }

    log_.Information(
      "{IdentityName} added {InputId}",
      u.Identity.Name,
      input.id
    );

    Artifact? artifact = await database_.GetArtifact(input.id, input.processor);
    Processor proc = await database_.GetProcessor(input.processor);
    if (proc.direct_collect &&
        !ArtifactCollectRequest.TryGetCollectorModule(input.id, out string? _)) {
      return InvalidLocation(input.id);
    }

    bool is_admin = u.IsInRole("Administrator");
    bool needs_approval = proc.requires_approval && !is_admin;

    if (artifact == null) {
      if (needs_approval) {
        await database_.AddPendingArtifact(
          new PendingArtifact {
            id = input.id,
            processor = input.processor,
            filter = input.filter,
            config = input.config,
            requested_by = u.Identity.Name
          }
        );

        await event_service_.LogEvent(
          "API",
          $"Artifact {input.processor}/{input.id} requested and pending approval",
          EventSeverity.WARNING,
          u.Identity.Name
        );
        return Ok(
          new {
            Message = "Artifact requested and pending administrator approval."
          }
        );
      }

      artifact =
        await aps_.AddArtifact(
          input.id,
          input.processor,
          input.filter,
          input.config,
          true
        );
    } else if (!artifact.root) {
      artifact.root = true;
      await database_.UpdateArtifact(artifact);
    } else {
      return Ok(
        new {
          Message = $"{input.processor}/{input.id} already Exists!"
        }
      );
    }

    if (proc.is_external) {
      await event_service_.LogEvent(
        "API",
        $"Artifact {input.processor}/{input.id} was added (EXTERNAL - skipped sync)",
        EventSeverity.INFO,
        u.Identity.Name
      );
      return Ok(input);
    }

    if (proc.direct_collect) {
      await aps_.Collect(input.id, input.processor);
    } else {
      await aps_.Ingest(artifact);
    }

    await event_service_.LogEvent(
      "API",
      $"Artifact {input.processor}/{input.id} was added",
      EventSeverity.SUCCESS,
      u.Identity.Name
    );

    return Ok(input);
  }

  [HttpGet("pending")]
  [Authorize(Roles = "Administrator")]
  public async Task<IEnumerable<PendingArtifact>> GetPending() {
    return await database_.GetPendingArtifacts();
  }

  [HttpPost("approve")]
  [Authorize(Roles = "Administrator")]
  public async Task<ActionResult> Approve(
    [FromBody] ArtifactValidationInput input) {
    PendingArtifact? pending =
      await database_.GetPendingArtifact(input.processor, input.id);
    if (pending == null) {
      return NotFound("Pending artifact not found");
    }

    Processor pending_processor = await database_.GetProcessor(pending.processor);
    if (pending_processor.direct_collect &&
        !ArtifactCollectRequest.TryGetCollectorModule(pending.id, out string? _)) {
      return InvalidLocation(pending.id);
    }

    // Create actual artifact
    Artifact artifact = await aps_.AddArtifact(
                          pending.id,
                          pending.processor,
                          pending.filter,
                          pending.config,
                          true
                        );

    // Delete pending
    await database_.DeletePendingArtifact(input.processor, input.id);

    Processor proc = await database_.GetProcessor(input.processor);

    if (proc.is_external) {
      await event_service_.LogEvent(
        "API",
        $"Artifact {input.processor}/{input.id} was APPROVED (EXTERNAL - skipped sync)",
        EventSeverity.INFO,
        HttpContext.User.Identity?.Name ?? "Unknown"
      );
      return Ok(
        new {
          Message = "Artifact approved (External)"
        }
      );
    }

    if (proc.direct_collect) {
      await aps_.Collect(input.id, input.processor);
    } else {
      await aps_.Ingest(artifact);
    }

    await event_service_.LogEvent(
      "API",
      $"Artifact {input.processor}/{input.id} was APPROVED",
      EventSeverity.SUCCESS,
      HttpContext.User.Identity?.Name ?? "Unknown"
    );

    return Ok(
      new {
        Message = "Artifact approved and sync started"
      }
    );
  }

  [HttpPost("reject")]
  [Authorize(Roles = "Administrator")]
  public async Task<ActionResult> Reject(
    [FromBody] ArtifactRejectInput input) {
    bool result =
      await database_.DeletePendingArtifact(input.processor, input.id);
    if (!result) {
      return NotFound();
    }

    string reason_suffix = string.IsNullOrWhiteSpace(input.reason)
                             ? string.Empty
                             : $": {input.reason.Trim()}";
    await event_service_.LogEvent(
      "API",
      $"Artifact {input.processor}/{input.id} was REJECTED{reason_suffix}",
      EventSeverity.WARNING,
      HttpContext.User.Identity?.Name ?? "Unknown"
    );

    return Ok(
      new {
        Message = "Artifact request rejected"
      }
    );
  }

  // POST: api/Artifact/track
  [HttpPost("track")]
  public async Task<ActionResult>
    Track([FromBody] ArtifactTrackInput request) {
    if (await aps_.Track(request.id, request.processor)) {
      await event_service_.LogEvent(
        "API",
        $"Re-track triggered for {request.processor}/{request.id}",
        EventSeverity.INFO,
        HttpContext.User.Identity?.Name ?? "Unknown"
      );
      return Ok($"{request.processor}->{request.id} being reprocessed");
    }

    return BadRequest("Something went wrong");
  }

  /* Both run as background jobs (see JobsController): 202 with the job,
     or 409 while another job runs. */
  [HttpPost("track/all")]
  [Authorize(Roles = "Administrator")]
  public async Task<ActionResult> TrackAll() {
    return await jobs_.Start(
             JobKinds.TRACK,
             null,
             HttpContext.User.Identity?.Name ?? "Unknown"
           );
  }

  [HttpPost("validate/all")]
  [Authorize(Roles = "Administrator")]
  public async Task<ActionResult> ValidateAllArtifacts() {
    return await jobs_.Start(
             JobKinds.VALIDATE,
             null,
             HttpContext.User.Identity?.Name ?? "Unknown"
           );
  }

  [HttpPost("validate")]
  public async Task<ActionResult> ValidateArtifact(
    [FromBody] ArtifactValidationInput input) {
    await aps_.Validate(input.id, input.processor, input.force);
    await event_service_.LogEvent(
      "API",
      $"Validation triggered for {input.processor}/{input.id}",
      EventSeverity.INFO,
      HttpContext.User.Identity?.Name ?? "Unknown"
    );
    return Ok($"Validating {input.id} artifacts!");
  }

  // DELETE: api/Artifact/
  [HttpDelete]
  [Authorize(Roles = "Administrator")]
  public async Task<ActionResult> Delete([FromBody] DeleteArtifactInput input) {
    Artifact? artifact = await database_.GetArtifact(input.id, input.processor);
    if (artifact == null) {
      return NotFound();
    }

    if (!await database_.DeleteArtifact(artifact)) {
      return Problem();
    }

    await event_service_.LogEvent(
      "API",
      $"Artifact {input.processor}/{input.id} was deleted",
      EventSeverity.WARNING,
      HttpContext.User.Identity?.Name ?? "Unknown"
    );

    return Ok(artifact);
  }

  [HttpPost("collect")]
  public async Task<ActionResult> Collect(ArtifactCollectRequest request) {
    if (!ArtifactCollectRequest.TryGetCollectorModule(
          request.location,
          out string? _
        )) {
      return InvalidLocation(request.location);
    }

    if (StoragePath.IsSet(request.storage_path)) {
      /* Without an override the key names the host the file came from, so a
         user can only add files that say where they are from. An override
         replaces that, e.g. https://virus.example/payload.exe stored as
         maven/repo.maven.org/friendly.jar, so only administrators may set
         one. Checked before the path itself, so others learn nothing about
         which paths would pass. */
      if (!HttpContext.User.IsInRole("Administrator")) {
        string user = HttpContext.User.Identity?.Name ?? "Unknown";
        log_.Warning(
          "{User} was refused the storage path {StoragePath} for {Location}",
          user,
          request.storage_path,
          request.location
        );
        await event_service_.LogEvent(
          "API",
          $"Refused manual collection of {request.location}: only administrators can set a storage path ({request.module}/{request.storage_path})",
          EventSeverity.WARNING,
          user
        );
        return Problem(
          detail:
          "Only administrators can set storage_path. Leave it out to store " +
          "the file at the path of its URL.",
          statusCode: StatusCodes.Status403Forbidden,
          title: "Storage path not allowed"
        );
      }

      if (!StoragePath.TryValidate(
            request.storage_path,
            request.module,
            out string? problem
          )) {
        return Problem(
          detail: InvalidStoragePathException.DescribeProblem(
            request.storage_path,
            problem
          ),
          statusCode: StatusCodes.Status400BadRequest,
          title: "Invalid storage path"
        );
      }
    }

    log_.Information("Collecting {RequestLocation}", request.location);
    /* A new request, so that force stays ignored. */
    await aps_.Collect(
      new ArtifactCollectRequest {
        location = request.location,
        module = request.module,
        storage_path = request.storage_path
      }
    );
    string stored_as = StoragePath.IsSet(request.storage_path)
                         ? $", stored as {request.module}/{request.storage_path}"
                         : "";
    await event_service_.LogEvent(
      "API",
      $"Manual collection triggered for {request.module}/{request.location}{stored_as}",
      EventSeverity.INFO,
      HttpContext.User.Identity?.Name ?? "Unknown"
    );
    return Ok("OK");
  }

  /// <summary>
  ///   400 response for a location no collector can handle, e.g. a
  ///   direct-collect artifact added without its protocol.
  /// </summary>
  /// <param name="location">The rejected location.</param>
  /// <returns>A ProblemDetails response explaining the expected format.</returns>
  private ObjectResult InvalidLocation(string location) {
    return Problem(
      detail: InvalidCollectLocationException.DescribeProblem(location),
      statusCode: StatusCodes.Status400BadRequest,
      title: "Invalid artifact location"
    );
  }
}
