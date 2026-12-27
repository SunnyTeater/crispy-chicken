using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CodecConverter.Services;

/// <summary>
/// Freigeben und Verwerfen laufen im Hintergrund. Die Anfrage der Plugin-Seite kommt sofort zurueck, auch wenn
/// viele Freigaben anstehen oder die Dateien auf einem langsamen Netzlaufwerk liegen. Sonst bricht ein vorgeschalteter
/// Proxy die Anfrage mit 504 ab und Jellyfin stoppt dabei auch die restlichen Freigaben.
/// </summary>
public sealed partial class JobRunner
{
    private const string ApproveDecision = "Approve";
    private const string RejectDecision = "Reject";

    // Der Abgleich der Playlists und Sammlungen wird fuer mehrere Freigaben hintereinander wiederverwendet.
    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _decisionSignal = new(0);
    private Task? _decisionLoop;

    /// <summary>
    /// Gets die Anzahl der beauftragten, noch nicht erledigten Freigaben und Verwerfungen.
    /// </summary>
    public int PendingDecisions => _store.Snapshot().Count(j => j.Decision is not null && j.State == JobState.AwaitingApproval);

    /// <summary>
    /// Beauftragt die Freigabe oder das Verwerfen eines Jobs. Offensichtliche Hindernisse werden sofort gemeldet,
    /// alles Weitere (Pruefung der neuen Datei, Loeschen) erledigt der Hintergrund.
    /// </summary>
    /// <param name="id">Die Job-Id.</param>
    /// <param name="approve">True = freigeben, false = verwerfen.</param>
    /// <returns>Fehlertext oder null.</returns>
    public string? RequestDecision(string id, bool approve)
    {
        var job = _store.Find(id);
        if (job is null)
        {
            return "Job nicht gefunden.";
        }

        if (job.State != JobState.AwaitingApproval)
        {
            return "Dieser Job wartet nicht auf Freigabe.";
        }

        if (job.Decision is not null)
        {
            // Schon beauftragt (etwa doppelt geklickt).
            return string.Equals(job.Decision, approve ? ApproveDecision : RejectDecision, StringComparison.Ordinal)
                ? null
                : "Für diesen Job ist schon " + (approve ? "das Verwerfen" : "die Freigabe") + " beauftragt.";
        }

        if (IsBeingPlayed(job))
        {
            return "Die Datei wird gerade abgespielt. Bitte nach der Wiedergabe " + (approve ? "freigeben." : "verwerfen.");
        }

        QueueDecision(job, approve, automatic: false);
        return null;
    }

    /// <summary>
    /// Beauftragt die Freigabe aller wartenden Jobs.
    /// </summary>
    /// <returns>Anzahl der Auftraege und die Jobs, die gerade nicht freigegeben werden koennen.</returns>
    public (int Queued, List<string> Errors) RequestApproveAll()
    {
        var queued = 0;
        var errors = new List<string>();
        foreach (var id in _store.IdsInState(JobState.AwaitingApproval))
        {
            var job = _store.Find(id);
            if (job is null)
            {
                continue;
            }

            if (job.Decision is not null)
            {
                queued += string.Equals(job.Decision, ApproveDecision, StringComparison.Ordinal) ? 1 : 0;
                continue;
            }

            var error = RequestDecision(id, true);
            if (error is null)
            {
                queued++;
            }
            else
            {
                errors.Add(job.Name + ": " + error);
            }
        }

        return (queued, errors);
    }

    private void QueueDecision(Job job, bool approve, bool automatic)
    {
        _store.Update(job, j =>
        {
            j.Decision = approve ? ApproveDecision : RejectDecision;
            j.DecisionAutomatic = automatic;
            j.DecisionRequested = DateTime.UtcNow;
            j.DecisionError = null;
        });
        _decisionSignal.Release();
    }

    private static string DecisionErrorText(bool approve, bool automatic, string error)
    {
        var action = approve ? (automatic ? "Automatische Freigabe" : "Freigabe") : "Verwerfen";
        return error.StartsWith("Freigabe nicht möglich", StringComparison.Ordinal)
            ? (automatic ? "Automatische " + error : error)
            : action + " nicht möglich: " + error;
    }

    private Job? NextDecision(ISet<string> deferred)
    {
        foreach (var job in _store.Snapshot().Where(j => j.Decision is not null && !deferred.Contains(j.Id)).OrderBy(j => j.DecisionRequested ?? DateTime.MinValue))
        {
            if (job.State == JobState.AwaitingApproval)
            {
                return _store.Find(job.Id);
            }

            // Inzwischen anders erledigt: Auftrag verwerfen.
            if (_store.Find(job.Id) is { } stale)
            {
                _store.Update(stale, j => j.Decision = null);
            }
        }

        return null;
    }

    private async Task DecisionLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                // Auch ohne Signal regelmaessig nachsehen: Auftraege aus der Zeit vor einem Neustart.
                await _decisionSignal.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);

                // Kurz nach dem Serverstart kennt Jellyfin sein ffprobe noch nicht; ohne Pruefung keine Freigabe.
                if (string.IsNullOrEmpty(_mediaEncoder.ProbePath))
                {
                    continue;
                }

                await DrainDecisionsAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Codec Converter: Fehler beim Abarbeiten der Freigaben");
            }
        }
    }

    private async Task DrainDecisionsAsync(CancellationToken token)
    {
        Dictionary<Guid, List<LinkEntry>>? snapshot = null;
        var snapshotTime = DateTime.MinValue;
        var deferred = new HashSet<string>(StringComparer.Ordinal);
        while (!token.IsCancellationRequested && NextDecision(deferred) is { } job)
        {
            // Wird der Job gerade umbenannt, dauert das nur Sekunden: spaeter erneut versuchen statt scheitern.
            if (job.PendingRename is not null)
            {
                deferred.Add(job.Id);
                continue;
            }

            if (snapshot is null || DateTime.UtcNow - snapshotTime > SnapshotLifetime)
            {
                snapshot = _links.Snapshot();
                snapshotTime = DateTime.UtcNow;
            }

            var approve = string.Equals(job.Decision, ApproveDecision, StringComparison.Ordinal);
            string? error;
            try
            {
                error = approve
                    ? await ApproveAsync(job.Id, job.DecisionAutomatic, snapshot, token).ConfigureAwait(false)
                    : await RejectAsync(job.Id, snapshot, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Jellyfin wird beendet: der Auftrag bleibt gespeichert und wird nach dem Neustart erledigt.
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Codec Converter: {Action} von {Name} fehlgeschlagen", approve ? "Freigabe" : "Verwerfen", job.Name);
                error = "Unerwarteter Fehler: " + ex.Message;
            }

            var automatic = job.DecisionAutomatic;
            var text = error is null ? null : DecisionErrorText(approve, automatic, error);
            _store.Update(job, j =>
            {
                j.Decision = null;
                j.DecisionAutomatic = false;
                j.DecisionRequested = null;
                j.DecisionError = text;
            });

            if (error is not null)
            {
                const string Prefix = "Freigabe nicht möglich: ";
                var reason = error.StartsWith(Prefix, StringComparison.Ordinal) ? error[Prefix.Length..] : error;
                _log.Add((approve ? "FREIGABE" : "VERWERFEN") + " NICHT MÖGLICH " + job.Name + ": " + reason);
                _logger.LogInformation("Codec Converter: {Action} von {Name} nicht möglich: {Error}", approve ? "Freigabe" : "Verwerfen", job.Name, error);
            }
        }
    }
}
