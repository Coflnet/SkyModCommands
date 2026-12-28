using System;
using System.Globalization;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Newtonsoft.Json;

namespace Coflnet.Sky.Commands.MC;

[CommandDescription("Calculate with +, -, *, /, parentheses and k/m/b amounts",
    "Tax estimates: ahtax(amount), listingtax(amount), salestax(amount), bazaartax(amount)",
    "Auction estimates follow /cofl ahtax; Bazaar assumes 1.125%",
    "Example: /cofl calc 10m - ahtax(10m)")]
public class CalcCommand : McCommand
{
    public override bool IsPublic => true;

    public override Task Execute(MinecraftSocket socket, string arguments)
    {
        try
        {
            if (arguments == null || arguments.Length > 2048)
                throw new FormatException("Expression is too long.");
            var expression = JsonConvert.DeserializeObject<string>(arguments);
            if (string.IsNullOrWhiteSpace(expression))
                throw new FormatException("Use /cofl calc 10m - ahtax(10m).");
            if (expression.Length > 256)
                throw new FormatException("Use at most 256 characters.");
            var result = new Parser(expression).Evaluate();
            socket.SendMessage("= " + result.ToString("G29", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is DivideByZeroException || ex is JsonException)
        {
            socket.SendMessage("Invalid calculation: " + ex.Message);
        }
        return Task.CompletedTask;
    }

    private sealed class Parser(string text)
    {
        private int position;
        private int depth;
        private readonly DateTime now = DateTime.UtcNow;

        public decimal Evaluate()
        {
            var result = Expression();
            SkipSpace();
            if (position != text.Length)
                throw new FormatException("Unexpected input.");
            return result;
        }

        private void SkipSpace()
        {
            while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
        }

        private bool Take(char token)
        {
            SkipSpace();
            if (position >= text.Length || text[position] != token) return false;
            position++;
            return true;
        }

        private decimal Expression()
        {
            var value = Product();
            while (true)
            {
                if (Take('+')) value += Product();
                else if (Take('-')) value -= Product();
                else return value;
            }
        }

        private decimal Product()
        {
            var value = Atom();
            while (true)
            {
                if (Take('*')) value *= Atom();
                else if (Take('/')) value /= Atom();
                else return value;
            }
        }

        private decimal Atom()
        {
            if (++depth > 32) throw new FormatException("Nesting exceeds 32 levels.");
            try
            {
                if (Take('+')) return Atom();
                if (Take('-')) return -Atom();
                if (Take('(')) return Parenthesized();
                SkipSpace();
                if (position < text.Length && char.IsLetter(text[position])) return Tax();
                return Number();
            }
            finally { depth--; }
        }

        private decimal Parenthesized()
        {
            var value = Expression();
            if (!Take(')')) throw new FormatException("Expected closing parenthesis.");
            return value;
        }

        private decimal Number()
        {
            SkipSpace();
            var start = position;
            while (position < text.Length && (char.IsAsciiDigit(text[position]) || text[position] == '.')) position++;
            if (!decimal.TryParse(text[start..position], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
                throw new FormatException("Expected a decimal number.");
            if (position == text.Length) return value;
            var multiplier = char.ToLowerInvariant(text[position]) switch { 'k' => 1000m, 'm' => 1000000m, 'b' => 1000000000m, _ => 1m };
            if (multiplier != 1) position++;
            return value * multiplier;
        }

        private decimal Tax()
        {
            var start = position;
            while (position < text.Length && char.IsLetter(text[position])) position++;
            var name = text[start..position].ToLowerInvariant();
            if (!Take('(')) throw new FormatException("Tax functions require an amount in parentheses.");
            var amount = Parenthesized();
            if (amount < 0 || amount > long.MaxValue) throw new FormatException("Tax amounts must be between zero and Int64.MaxValue.");
            // Split the shared auction estimate into its listing tier and remaining claiming fee.
            var tierAmount = (long)amount;
            var listingRate = tierAmount >= 100000000 ? 2.5m : tierAmount > 10000000 ? 2m : 1m;
            var totalRate = (decimal)FlipInstance.GetFeeRateForStartingBid(tierAmount, now);
            var rate = name switch
            {
                "ahtax" => totalRate,
                "listingtax" => listingRate,
                "salestax" => totalRate - listingRate,
                "bazaartax" => 1.125m,
                _ => throw new FormatException("Unknown tax function.")
            };
            return amount * rate / 100;
        }
    }
}
