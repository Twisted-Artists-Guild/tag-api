// <copyright file="ReminderService.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Controllers
{
    using TAGWEBAPI.Data;

    /// <summary>
    /// Runs the reminder job once a minute: anyone holding a ticket to an event starting within a day is reminded at 24 hours, 2 hours
    /// and 30 minutes before. Switch off with Reminders:Enabled=false; change the pace with Reminders:IntervalSeconds (10 to 3600).
    /// Safe to run on several servers: each reminder has a unique key, so it is only ever made once.
    /// </summary>
    public class ReminderService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopes;
        private readonly IConfiguration _configuration;
        private readonly ILogger<ReminderService> _logger;

        public ReminderService(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<ReminderService> logger)
        {
            _scopes = scopes;
            _configuration = configuration;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_configuration.GetValue("Reminders:Enabled", true))
            {
                return;
            }

            var seconds = Math.Clamp(_configuration.GetValue("Reminders:IntervalSeconds", 60), 10, 3600);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
            try
            {
                do
                {
                    await RunOnceAsync().ConfigureAwait(false);
                }
                while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                // The app is stopping.
            }
        }

        private async Task RunOnceAsync()
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<TAGDBContext>();
                var pinger = scope.ServiceProvider.GetService<NotificationPinger>();
                var created = await new EventNotifier(context, pinger).RunRemindersAsync(DateTime.UtcNow).ConfigureAwait(false);
                if (created > 0)
                {
                    _logger.LogInformation("Created {Count} event reminders", created);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The event reminder job failed; it will try again");
            }
        }
    }
}
