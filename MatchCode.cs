using System;
using System.Security.Cryptography;
using System.Text;

namespace WarButBetterBackend
{
    /// <summary>
    /// Short codes players type to join a match, e.g. "K7M2QX". Keep in sync with
    /// Constants.matchCodeLength in the Flutter app.
    /// </summary>
    public static class MatchCode
    {
        public const int Length = 6;

        /// <summary>Letters and digits without look-alikes (no 0/O, 1/I/L): 31^6 ≈ 887 million codes.</summary>
        public const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

        public static string NewCode()
        {
            Span<char> chars = stackalloc char[Length];
            for (int i = 0; i < Length; i++)
            {
                chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
            }
            return new string(chars);
        }

        /// <summary>
        /// Canonical form of what a player typed: upper case, without spaces or dashes.
        /// Returns null if it can't be a match code.
        /// </summary>
        public static string? Normalize(string? input)
        {
            if (string.IsNullOrWhiteSpace(input) || input.Length > 32) return null;

            var builder = new StringBuilder(Length);
            foreach (char c in input)
            {
                if (char.IsWhiteSpace(c) || c == '-') continue;
                char upper = char.ToUpperInvariant(c);
                if (Alphabet.IndexOf(upper) < 0) return null;
                builder.Append(upper);
            }
            return builder.Length == Length ? builder.ToString() : null;
        }
    }
}
