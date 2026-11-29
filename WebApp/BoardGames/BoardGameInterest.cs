using System;

namespace WebApp.BoardGames
{
    public class BoardGameInterest
    {
        public Guid Id { get; set; }
        public string Email { get; set; }
        public string NormalizedEmail { get; set; }
        public string Role { get; set; }
        public string Locale { get; set; }
        public DateTime ConsentedAt { get; set; }
        public string ConsentVersion { get; set; }
    }

    public class BoardGameInterestInput
    {
        public string Email { get; set; }
        public string Role { get; set; }
        public string Locale { get; set; }
        public bool Consent { get; set; }
        public string Website { get; set; }
    }
}
