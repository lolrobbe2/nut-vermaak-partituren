
using nut_vermaak_partituren.Configuration;
using System;
using System.Collections.Generic;
using Google.Apis.Drive.v3;

namespace nut_vermaak_partituren.Infrastructure.GoogleDrive;
#nullable enable
/// <summary>
/// Provides a DriveService that automatically reloads when
/// the configured refresh token changes.
/// </summary>
public sealed class GoogleDriveServiceProvider : IDisposable
{
    private readonly object _lock = new();

    private DriveService? _currentService;
    private string? _currentRefreshToken;

    // Keep replaced services alive until shutdown so that
    // requests already using them are not interrupted.
    private readonly List<DriveService> _retiredServices = new();

    private bool _disposed;

    public DriveService GetService()
    {
        string? refreshToken = AppEnv.GoogleDriveRefreshToken;

        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            throw new InvalidOperationException(
                "Google Drive has not been connected yet.");
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Reuse the current service if the token hasn't changed.
            if (_currentService != null &&
                string.Equals(
                    _currentRefreshToken,
                    refreshToken,
                    StringComparison.Ordinal))
            {
                return _currentService;
            }

            // Create a new service using the latest token.
            DriveService newService =
                GoogleDriveServiceFactory.Create(
                    AppEnv.GoogleClientId,
                    AppEnv.GoogleClientSecret,
                    refreshToken,
                    AppEnv.RootAddress,
                    "Nut Vermaak Partituren");

            if (_currentService != null)
            {
                _retiredServices.Add(_currentService);
            }

            _currentService = newService;
            _currentRefreshToken = refreshToken;

            return _currentService;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            _currentService?.Dispose();

            foreach (DriveService service in _retiredServices)
            {
                service.Dispose();
            }

            _retiredServices.Clear();
            _currentService = null;
            _currentRefreshToken = null;
        }
    }
}
