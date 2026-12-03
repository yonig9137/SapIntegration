using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using Foundation.Config;

namespace Foundation.Mail
{
    /// <summary>SMTP settings, from the local config file.</summary>
    public sealed class SmtpOptions
    {
        public string Host { get; set; } = string.Empty;

        public int Port { get; set; } = 25;

        public bool UseSsl { get; set; }

        public string? User { get; set; }

        [Encrypt]
        public string? Password { get; set; }

        public string From { get; set; } = string.Empty;

        public string? FromName { get; set; }

        public int TimeoutSeconds { get; set; } = 60;
    }

    /// <summary>A message to send. Recipient lists accept addresses separated by <c>;</c> or <c>,</c>.</summary>
    public sealed class MailMessageData
    {
        public string To { get; set; } = string.Empty;

        public string? Cc { get; set; }

        public string? Bcc { get; set; }

        public string Subject { get; set; } = string.Empty;

        public string Body { get; set; } = string.Empty;

        public bool IsHtml { get; set; }

        /// <summary>Full paths of files to attach.</summary>
        public IList<string> Attachments { get; } = new List<string>();
    }

    public interface IMailSender
    {
        Task SendAsync(MailMessageData message, CancellationToken cancellationToken = default);
    }

    /// <summary>Sends mail directly through SMTP. Thread-safe: each send uses its own client.</summary>
    public sealed class SmtpMailSender : IMailSender
    {
        private readonly SmtpOptions _options;

        public SmtpMailSender(SmtpOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrWhiteSpace(options.Host)) throw new ArgumentException("SMTP host is empty.", nameof(options));
            if (string.IsNullOrWhiteSpace(options.From)) throw new ArgumentException("SMTP From address is empty.", nameof(options));
        }

        public async Task SendAsync(MailMessageData message, CancellationToken cancellationToken = default)
        {
            var to = ParseAddresses(message.To);
            if (to.Count == 0) throw new ArgumentException("The message has no recipients.", nameof(message));

            using (var mail = new MailMessage())
            using (var client = new SmtpClient(_options.Host, _options.Port))
            {
                mail.From = new MailAddress(_options.From, _options.FromName ?? _options.From);
                foreach (var a in to) mail.To.Add(a);
                foreach (var a in ParseAddresses(message.Cc)) mail.CC.Add(a);
                foreach (var a in ParseAddresses(message.Bcc)) mail.Bcc.Add(a);
                mail.Subject = message.Subject.Replace("\r", " ").Replace("\n", " ");
                mail.Body = message.Body;
                mail.IsBodyHtml = message.IsHtml;
                mail.SubjectEncoding = System.Text.Encoding.UTF8;
                mail.BodyEncoding = System.Text.Encoding.UTF8;

                foreach (var path in message.Attachments)
                {
                    if (!File.Exists(path)) throw new FileNotFoundException("Attachment not found.", path);
                    mail.Attachments.Add(new Attachment(path));
                }

                client.EnableSsl = _options.UseSsl;
                client.Timeout = _options.TimeoutSeconds * 1000;
                client.DeliveryMethod = SmtpDeliveryMethod.Network;
                if (!string.IsNullOrEmpty(_options.User))
                {
                    client.UseDefaultCredentials = false;
                    client.Credentials = new NetworkCredential(_options.User, _options.Password);
                }

                using (cancellationToken.Register(() => client.SendAsyncCancel()))
                {
                    await client.SendMailAsync(mail).ConfigureAwait(false);
                }
            }
        }

        /// <summary>Splits "a@x.com; b@y.com, c@z.com" into addresses. Invalid entries throw, so a typo is not silently dropped.</summary>
        public static IReadOnlyList<MailAddress> ParseAddresses(string? list)
        {
            if (string.IsNullOrWhiteSpace(list)) return new List<MailAddress>();
            return list!.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(s => new MailAddress(s))
                .ToList();
        }
    }
}
