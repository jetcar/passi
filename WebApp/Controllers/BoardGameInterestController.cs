using System;
using System.Net.Mail;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using WebApp.BoardGames;

namespace WebApp.Controllers
{
    [ApiController]
    [Route("api/board-games/interest")]
    public sealed class BoardGameInterestController : ControllerBase
    {
        private const string ConsentVersion = "board-games-v1";
        private const string NormalizedEmailIndex = "IX_BoardGameInterests_NormalizedEmail";
        private readonly WebAppDbContext _db;
        private readonly IAntiforgery _antiforgery;
        private readonly BoardGameInterestRateLimiter _rateLimiter;

        public BoardGameInterestController(WebAppDbContext db, IAntiforgery antiforgery,
            BoardGameInterestRateLimiter rateLimiter)
        {
            _db = db;
            _antiforgery = antiforgery;
            _rateLimiter = rateLimiter;
        }

        [HttpGet("token")]
        [ResponseCache(NoStore = true)]
        public IActionResult Token()
        {
            var tokens = _antiforgery.GetAndStoreTokens(HttpContext);
            return Ok(new { csrfToken = tokens.RequestToken, csrfHeaderName = tokens.HeaderName });
        }

        [HttpPost]
        [RequestSizeLimit(4096)]
        public async Task<IActionResult> Subscribe([FromBody] BoardGameInterestInput input)
        {
            if (!_rateLimiter.TryAcquire(HttpContext))
                return StatusCode(StatusCodes.Status429TooManyRequests,
                    new { errors = "Too many requests. Please try again later." });

            if (input == null)
                return BadRequest(new { errors = "Invalid request." });

            // Quietly discard bot submissions, without creating a database row.
            if (!string.IsNullOrEmpty(input.Website))
                return Ok(new { accepted = true });

            var email = input.Email?.Trim();
            if (email == null || email.Length > 254 ||
                !MailAddress.TryCreate(email, out var address) ||
                !string.Equals(address.Address, email, StringComparison.Ordinal) ||
                !address.Host.Contains('.', StringComparison.Ordinal) ||
                input.Role is not ("player" or "creator" or "publisher") ||
                input.Locale is not ("ru" or "en") || !input.Consent)
                return BadRequest(new { errors = "Invalid signup details." });

            _db.BoardGameInterests.Add(new BoardGameInterest
            {
                Id = Guid.NewGuid(),
                Email = email,
                NormalizedEmail = email.ToLowerInvariant(),
                Role = input.Role,
                Locale = input.Locale,
                ConsentedAt = DateTime.UtcNow,
                ConsentVersion = ConsentVersion,
            });

            try
            {
                await _db.SaveChangesAsync(HttpContext.RequestAborted);
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException
                { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: NormalizedEmailIndex })
            {
                // An existing signup, including one inserted concurrently, has the same public response.
                // The original role and consent record remain untouched.
            }

            return Ok(new { accepted = true });
        }
    }
}
