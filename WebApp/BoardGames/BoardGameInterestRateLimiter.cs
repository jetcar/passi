using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace WebApp.BoardGames
{
    /// <summary>Bounded per-browser signup limits, evaluated after MVC validates antiforgery.</summary>
    public sealed class BoardGameInterestRateLimiter
    {
        private const int MaxClients = 4096;
        private const int MaxAttemptsPerMinute = 10;
        private const int MaxTotalAttemptsPerMinute = 1200;
        private static readonly TimeSpan WindowLength = TimeSpan.FromMinutes(1);
        private readonly Dictionary<string, Window> _windows = new();
        private readonly object _gate = new();
        private readonly string _antiforgeryCookieName;
        private Window _total = new(DateTime.MinValue, 0);

        public BoardGameInterestRateLimiter(IOptions<AntiforgeryOptions> options)
        {
            _antiforgeryCookieName = options.Value.Cookie.Name;
        }

        public bool TryAcquire(HttpContext context)
        {
            // All visitors share the proxy's connection address. Use the antiforgery
            // cookie already validated by MVC, without trusting forwarded headers or
            // keeping the token itself in memory. A separate aggregate cap bounds abuse.
            var cookie = _antiforgeryCookieName == null ? null : context.Request.Cookies[_antiforgeryCookieName];
            if (string.IsNullOrEmpty(cookie)) return false;
            var peer = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cookie)));
            var now = DateTime.UtcNow;

            lock (_gate)
            {
                if (now - _total.Start >= WindowLength) _total = new Window(now, 0);
                if (_total.Count >= MaxTotalAttemptsPerMinute) return false;
                if (_windows.TryGetValue(peer, out var window) && now - window.Start < WindowLength)
                {
                    if (window.Count >= MaxAttemptsPerMinute)
                        return false;

                    _windows[peer] = new Window(window.Start, window.Count + 1);
                    _total = new Window(_total.Start, _total.Count + 1);
                    return true;
                }

                if (_windows.Count >= MaxClients)
                {
                    foreach (var entry in new List<KeyValuePair<string, Window>>(_windows))
                    {
                        if (now - entry.Value.Start >= WindowLength)
                            _windows.Remove(entry.Key);
                    }

                    if (_windows.Count >= MaxClients && !_windows.ContainsKey(peer))
                        return false;
                }

                _windows[peer] = new Window(now, 1);
                _total = new Window(_total.Start, _total.Count + 1);
                return true;
            }
        }

        private record Window(DateTime Start, int Count);
    }
}
