using Microsoft.AspNetCore.Mvc;
using WhatsAppDockerManager.Models;
using WhatsAppDockerManager.Services;

namespace WhatsAppDockerManager.Controllers;

/// <summary>
/// Deleting a phone (sql/40_phone_delete.sql) — the container step. Called by PhoneOrchestrator
/// (PhoneDeletionSweeper) on the host the phone runs on, once the grace window is over.
///
///   POST /api/phones/{phoneId}/destroy?force=false
///
/// Unlike /logout this does not start a fresh container:
///   1. the container logs out of WhatsApp — DELETE http://localhost:{fastapi}/logout
///        baileys  → the linked device leaves the phone's list (best effort: a dead container
///                   cannot log out, and the session is wiped below either way)
///        cloudapi → Meta's override is removed. Not removed and !force → 502, nothing changed
///                   (same rule as /logout: without it Meta keeps delivering to whqueue)
///   2. PausePhoneContainerAsync: container removed, port released, auth/log/data dirs deleted,
///      docker_status = Stopped, host detached (GetPhonesForHostAsync / orphans never restart it)
///   3. any other container labelled phone_id = this phone (old revisions, a second host)
///   4. creds + pairing code cleared; cloudapi: tokens + waba/pnid cleared
///
/// phones.status is not touched here: it stays 'deleting' (DB trigger phones_deleting_guard)
/// until the data step deletes the row.
/// Phone row already gone → only step 3, 200 alreadyGone = true.
/// </summary>
[ApiController]
[Route("api/phones")]
public sealed class PhoneDestroyController : ControllerBase
{
    private const string ProviderCloudApi = "cloudapi";

    private readonly ISupabaseService _supabase;
    private readonly IContainerManager _containers;
    private readonly IDockerService _docker;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PhoneDestroyController> _logger;

    public PhoneDestroyController(
        ISupabaseService supabase,
        IContainerManager containers,
        IDockerService docker,
        IConfiguration configuration,
        ILogger<PhoneDestroyController> logger)
    {
        _supabase      = supabase;
        _containers    = containers;
        _docker        = docker;
        _configuration = configuration;
        _logger        = logger;
    }

    [HttpPost("{phoneId:guid}/destroy")]
    public async Task<IActionResult> Destroy(Guid phoneId, [FromQuery] bool force = false)
    {
        var steps = new Dictionary<string, object?>();
        var phone = await _supabase.GetPhoneByIdAsync(phoneId);

        _logger.LogInformation("[DESTROY] ▶ Start | phoneId={PhoneId} exists={Exists} force={Force}",
            phoneId, phone != null, force);

        if (phone == null)
        {
            steps["containers"] = await RemoveLabelledAsync(phoneId);
            _logger.LogInformation("[DESTROY] ✓ phone row already gone | phoneId={PhoneId}", phoneId);
            return Ok(new { success = true, alreadyGone = true, phoneId, steps });
        }

        var provider = string.IsNullOrWhiteSpace(phone.Provider) ? "baileys" : phone.Provider.Trim().ToLowerInvariant();
        var isCloud  = provider == ProviderCloudApi;

        // ── 1. logout inside the container ───────────────────────────────
        var (loggedOut, logout) = await ContainerLogoutAsync(phone, force);
        steps["logout"] = logout;

        if (isCloud && !loggedOut)
        {
            var forceAllowed = _configuration.GetValue("AppSettings:CloudApi:AllowForcedLogout", true);
            if (!force || !forceAllowed)
            {
                _logger.LogWarning("[DESTROY] ✗ cloudapi override not removed — nothing changed | phoneId={PhoneId}", phoneId);
                return StatusCode(502, new
                {
                    success = false,
                    error   = "Meta's webhook override was not removed — the phone was NOT torn down",
                    hint    = force ? "force is disabled by AppSettings:CloudApi:AllowForcedLogout"
                                    : "retried by PhoneOrchestrator; ?force=true tears down anyway",
                    phoneId, provider, steps,
                });
            }
            _logger.LogError("[DESTROY] ⚠ FORCED — Meta's override is still in place | phoneId={PhoneId}", phoneId);
        }

        // ── 2. container, port, dirs, docker status, host ───────────────
        try
        {
            var paused = await _containers.PausePhoneContainerAsync(phone);
            steps["container"] = paused ? "removed + detached" : "pause returned false";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[DESTROY] PausePhoneContainerAsync failed | phoneId={PhoneId}", phoneId);
            steps["container"] = new { error = ex.Message };
        }

        // ── 3. anything else carrying this phone_id ─────────────────────
        var leftovers = await RemoveLabelledAsync(phoneId);
        steps["containers"] = leftovers;

        try
        {
            await _docker.RemoveContainerByNameAsync(PhonePathHelper.ContainerName(phone.Number, phone.Id));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DESTROY] remove by name failed | phoneId={PhoneId}", phoneId);
        }

        // ── 4. session / tokens ─────────────────────────────────────────
        try
        {
            await _supabase.ClearPhoneCredsAsync(phone.Id);
            await _supabase.ClearPairingCodeAsync(phone.Id);
            if (isCloud && loggedOut)
                await _supabase.ClearPhoneCloudApiConfigAsync(phone.Id, true);
            steps["db"] = isCloud
                ? (loggedOut ? "creds + tokens + waba/pnid cleared" : "creds cleared, token KEPT (override still at Meta)")
                : "creds + pairing code cleared";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[DESTROY] clearing session failed | phoneId={PhoneId}", phoneId);
            steps["db"] = new { error = ex.Message };
        }

        // container still there = the step failed, Orchestrator retries
        var remaining = (await ListLabelledAsync(phoneId)).Count;
        var success   = remaining == 0;

        _logger.LogInformation("[DESTROY] {Mark} Done | phoneId={PhoneId} provider={Provider} loggedOut={LoggedOut} remaining={Remaining}",
            success ? "✓" : "✗", phoneId, provider, loggedOut, remaining);

        var body = new
        {
            success,
            phoneId,
            provider,
            loggedOut,
            forced            = isCloud && !loggedOut,
            remainingContainers = remaining,
            steps,
        };
        return success ? Ok(body) : StatusCode(500, body);
    }

    // DELETE /logout on the container's FastAPI port — both images expose it
    // (whatsapp-single app.delete('/logout'); cloudapi returns ok = Graph confirmed the override is gone).
    private async Task<(bool ok, object info)> ContainerLogoutAsync(Phone phone, bool force)
    {
        var (fastApiPort, _) = PortHashCalculator.GetBothPorts(phone.Id, _configuration);
        var port = phone.ApiPort ?? fastApiPort;

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var res  = await http.DeleteAsync($"http://localhost:{port}/logout?force={(force ? "true" : "false")}");
            var text = await res.Content.ReadAsStringAsync();

            _logger.LogInformation("[DESTROY] container /logout {Status} | phoneId={PhoneId} port={Port} body={Body}",
                (int)res.StatusCode, phone.Id, port, text);

            var ok = res.IsSuccessStatusCode;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("ok", out var okEl))
                    ok = okEl.ValueKind == System.Text.Json.JsonValueKind.True;
            }
            catch (System.Text.Json.JsonException) { /* non-JSON body: the status code decides */ }

            return (ok, new { port, status = (int)res.StatusCode, body = Trim(text) });
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[DESTROY] container unreachable on {Port} | phoneId={PhoneId}: {Msg}", port, phone.Id, ex.Message);
            return (false, new { port, error = "container unreachable", details = ex.Message });
        }
    }

    private async Task<List<string>> ListLabelledAsync(Guid phoneId)
    {
        var id = phoneId.ToString();
        var all = await _docker.ListContainersAsync(all: true);
        return all
            .Where(c => c.Labels != null && c.Labels.TryGetValue("phone_id", out var v)
                        && string.Equals(v, id, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.ID)
            .ToList();
    }

    private async Task<object> RemoveLabelledAsync(Guid phoneId)
    {
        var ids = await ListLabelledAsync(phoneId);
        var removed = new List<string>();
        foreach (var cid in ids)
        {
            if (await _docker.RemoveContainerAsync(cid))
                removed.Add(cid[..Math.Min(12, cid.Length)]);
        }
        return new { found = ids.Count, removed };
    }

    private static string Trim(string s) => s.Length <= 500 ? s : s[..500] + "…";
}
