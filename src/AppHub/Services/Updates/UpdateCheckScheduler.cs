using System;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models.Updates;
using AppHub.Infrastructure;

namespace AppHub.Services.Updates;

internal sealed class UpdateCheckScheduler(UpdateCoordinator coordinator, UpdateSettings settings, AppLogger logger) : IDisposable
{
	private CancellationTokenSource? _timer;

	public void Start()
	{
		Dispose();
		if (!settings.AutoCheck)
		{
			return;
		}
		_timer = new CancellationTokenSource();
		_ = ScheduleAsync(_timer.Token);
	}

	private async Task ScheduleAsync(CancellationToken token)
	{
		try
		{
			TimeSpan first = settings.CheckOnStartup ? TimeSpan.FromSeconds(Random.Shared.Next(30, 91))
				: TimeSpan.FromHours(Math.Clamp(settings.IntervalHours, 1, 720));
			await Task.Delay(first, token);
			while (!token.IsCancellationRequested)
			{
				await coordinator.CheckAllAsync(onlyDue: true);
				await Task.Delay(TimeSpan.FromMinutes(30), token);
			}
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) { }
		catch (Exception ex)
		{
			logger.Error("Update check scheduler stopped", ex);
		}
	}

	public void Dispose()
	{
		_timer?.Cancel();
		_timer?.Dispose();
		_timer = null;
	}
}
