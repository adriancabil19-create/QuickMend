using Microsoft.EntityFrameworkCore;
using QuickMend1.Data;
using QuickMend1.Models;

namespace QuickMend1.Services
{
    // Closes tickets left open on days that have ended, so old requests do
    // not inflate the "to confirm" badge forever and yesterday's line is not
    // carried into today's numbers. Runs at startup and then every hour.
    //   PENDING   (never confirmed)      -> CANCELLED "Expired: date passed without confirmation"
    //   CONFIRMED (never checked in)     -> NO_SHOW   "Did not check in"
    //   WAITING   (never called)         -> NO_SHOW   "Still in line when the day ended"
    // Every change is written to queue_ticket_events as the "system" user.
    public class QueueHousekeeping : BackgroundService
    {
        private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<QueueHousekeeping> _logger;

        public QueueHousekeeping(IServiceScopeFactory scopes, ILogger<QueueHousekeeping> logger)
        {
            _scopes = scopes;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Let startup schema upgrades finish first.
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) { return; }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var closed = await CloseEndedDaysAsync(stoppingToken);
                    if (closed > 0) _logger.LogInformation("Closed {Count} queue tickets from days that have ended.", closed);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Queue housekeeping failed; it will retry.");
                }

                try { await Task.Delay(Interval, stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }

        private async Task<int> CloseEndedDaysAsync(CancellationToken ct)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var today = DateTime.Today;
            var open = new List<string> { "PENDING", "CONFIRMED", "WAITING" };

            var stale = await db.QueueTickets
                .Where(t => t.ServiceDate < today && open.Contains(t.Status))
                .Take(500)
                .ToListAsync(ct);
            if (stale.Count == 0) return 0;

            var now = DateTime.Now;
            foreach (var t in stale)
            {
                var (to, note) = t.Status switch
                {
                    "PENDING" => ("CANCELLED", "Expired: date passed without confirmation"),
                    "CONFIRMED" => ("NO_SHOW", "Did not check in"),
                    _ => ("NO_SHOW", "Still in line when the day ended")
                };
                db.QueueTicketEvents.Add(new QueueTicketEvent
                {
                    TicketId = t.Id,
                    QueueNum = t.QueueNum,
                    ServiceDate = t.ServiceDate,
                    Action = "auto-close",
                    FromStatus = t.Status,
                    ToStatus = to,
                    Note = note,
                    By = "system",
                    At = now
                });
                t.Status = to;
                t.StatusNote = note;
                t.StatusUpdatedBy = "system";
                t.StatusUpdatedAt = now;
            }
            await db.SaveChangesAsync(ct);
            return stale.Count;
        }
    }
}
