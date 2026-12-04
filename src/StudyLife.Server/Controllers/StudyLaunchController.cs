// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StudyLife.Server.Auth;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Controllers;

/// <summary>
/// V5.0 launch &amp; materials API: the 31 concrete first-week tasks, the daily execution view
/// (current task, reduced-load modes, attempt gate, quick record) and the cloud-resource binding.
///
/// All endpoints are session-only: the plan, the task records and the user's own Netdisk links
/// are private study data. Nothing here fetches a link, reads a cookie or touches the file
/// system - the browser opens the resource in the user's own session.
/// </summary>
[ApiController]
[Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
[Route("api/studyplan")]
public class StudyLaunchController(IStudyLaunchService launch, IStudyResourceService resources) : ControllerBase
{
    private int UserId => HttpContext.SessionAuthUserId()!.Value;

    [HttpPost("launch/preview")]
    public async Task<LaunchImportPreviewDto> PreviewLaunch() => await launch.PreviewAsync(UserId);

    [HttpPost("launch/apply")]
    public async Task<IActionResult> ApplyLaunch()
    {
        var result = await launch.ApplyAsync(UserId);
        return result.Status switch
        {
            "applied" or "noop" => Ok(result),
            _ => BadRequest(result),
        };
    }

    [HttpGet("day")]
    public async Task<StudyDayDto> GetDay([FromQuery] DateTime? date) =>
        await launch.GetDayAsync(UserId, (date ?? DateTime.Today).Date);

    [HttpPut("day/mode")]
    public async Task<ActionResult<StudyDayDto>> SetDayMode(SetStudyDayModeRequestDto request) =>
        (await launch.SetDayModeAsync(UserId, request)).ToActionResult(this);

    [HttpGet("assets")]
    public async Task<IEnumerable<StudyAssetDto>> GetAssets() => await resources.GetAssetsAsync(UserId);

    [HttpGet("asset-roots")]
    public async Task<IEnumerable<StudyResourceRootDto>> GetRoots() => await resources.GetRootsAsync(UserId);

    /// <summary>Stable, URL-free index for the AI planner: 118 topic mappings + 44 concrete
    /// resources, filterable by subject/topic/teacher/lesson/type/evidence/binding state.</summary>
    [HttpGet("resources/catalog")]
    public async Task<StudyResourceCatalogDto> GetCatalog([FromQuery] StudyResourceQueryDto query) =>
        await resources.QueryCatalogAsync(UserId, query);

    /// <summary>"资料准备": today + the next study day, merged by resource.</summary>
    [HttpGet("resources/prep")]
    public async Task<StudyResourcePrepDto> GetPrep([FromQuery] DateTime? from, [FromQuery] int days = 2) =>
        await launch.GetPrepAsync(UserId, from ?? DateTime.Today, days);

    [HttpPost("assets/{key}/bind")]
    public async Task<ActionResult<StudyAssetDto>> BindAsset(string key, BindLaunchAssetRequestDto request) =>
        (await resources.BindAssetAsync(UserId, key, request)).ToActionResult(this);

    [HttpPost("assets/{key}/unbind")]
    public async Task<ActionResult<StudyAssetDto>> UnbindAsset(string key) =>
        (await resources.UnbindAssetAsync(UserId, key)).ToActionResult(this);

    /// <summary>Mark a candidate missing or version-uncertain (verified comes only from binding).</summary>
    [HttpPost("assets/{key}/state")]
    public async Task<ActionResult<StudyAssetDto>> MarkAssetState(string key, MarkStudyAssetStateRequestDto request) =>
        (await resources.MarkAssetStateAsync(UserId, key, request)).ToActionResult(this);

    [HttpPost("asset-roots/{key}/bind")]
    public async Task<ActionResult<StudyResourceRootDto>> BindRoot(string key, BindLaunchRootRequestDto request) =>
        (await resources.BindRootAsync(UserId, key, request)).ToActionResult(this);

    [HttpPost("tasks/{sessionId:int}/attempt")]
    public async Task<ActionResult<StudyDayDto>> MarkAttempt(int sessionId, StudyTaskAttemptRequestDto request) =>
        (await launch.MarkAttemptAsync(UserId, sessionId, request)).ToActionResult(this);

    [HttpPut("tasks/{sessionId:int}/record")]
    public async Task<ActionResult<StudyDayDto>> Record(int sessionId, StudyTaskRecordRequestDto request) =>
        (await launch.RecordAsync(UserId, sessionId, request)).ToActionResult(this);

    /// <summary>Starts or pauses the study run. The elapsed time is anchored on the server, so a
    /// background tab, a reload or a killed app process costs no study time.</summary>
    [HttpPost("tasks/{sessionId:int}/run")]
    public async Task<ActionResult<StudyDayDto>> SetRun(int sessionId, StudyTaskRunRequestDto request) =>
        (await launch.SetRunAsync(UserId, sessionId, request)).ToActionResult(this);

    /// <summary>"近期学习资料清单" - the next study days' resources with their real binding state.</summary>
    [HttpGet("materials")]
    public async Task<IEnumerable<StudyMaterialItemDto>> GetMaterials([FromQuery] int days = 2) =>
        await launch.GetMaterialsAsync(UserId, days);
}
