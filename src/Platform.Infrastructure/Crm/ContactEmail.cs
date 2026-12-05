using System.Net.Mail;

namespace Platform.Infrastructure.Crm;

internal static class ContactEmail
{
    internal static bool IsValid(string value) =>
        !value.Contains('\0') && !value.Any(char.IsWhiteSpace) && value.Count(c => c == '@') == 1 &&
        MailAddress.TryCreate(value, out var address) && address.Address == value &&
        address.User.Length > 0 && address.Host.Length > 0;
}
