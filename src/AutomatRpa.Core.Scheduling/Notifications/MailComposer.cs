using System.Globalization;
using System.Resources;
using System.Text;
using AutomatRpa.Abstractions.Notifications;

namespace AutomatRpa.Core.Scheduling.Notifications;

/// <summary>Writes the text of a notification mail (RF-015, CA-015.5): the flow, the run, its state, the step that
/// failed and a link to the run's detail in the web interface, and nothing else, so no output, parameter value or
/// secret ever reaches a mailbox (RNF-016). The texts come from the message catalog; v1 ships pt-BR (RNF-017).</summary>
public static class MailComposer
{
    private static readonly ResourceManager Catalog = new("AutomatRpa.Core.Scheduling.Notifications.MailMessages", typeof(MailComposer).Assembly);

    /// <summary>The mail of a failed or expired run.</summary>
    public static OutgoingMail ForRun(NotificationEvent notice, RunNotice run, string recipient, string runLinkBase, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(culture);
        var code = NotificationEvents.Code(notice);
        var body = new StringBuilder();
        body.AppendLine(Text("intro." + code, culture, run.FlowKey)).AppendLine();
        body.AppendLine(Text("line.flow", culture, run.FlowKey));
        body.AppendLine(Text("line.run", culture, run.RunId));
        body.AppendLine(Text("line.state", culture, run.State));
        if (run.FailedStep is { } step)
        {
            body.AppendLine(Text("line.step", culture, step));
        }

        if (run.FailureCategory is { } category)
        {
            body.AppendLine(Text("line.category", culture, category));
        }

        body.AppendLine(Text("line.requested", culture, Time(run.RequestedAt)));
        if (run.FinishedAt is { } finished)
        {
            body.AppendLine(Text("line.finished", culture, Time(finished)));
        }

        body.AppendLine(Text("line.link", culture, Link(runLinkBase, run.RunId))).AppendLine();
        body.AppendLine(Text("footer", culture));
        return new OutgoingMail(recipient, Text("subject." + code, culture, run.FlowKey), body.ToString());
    }

    /// <summary>The mail of a missed schedule fire.</summary>
    public static OutgoingMail ForSchedule(FlowNotice flow, string scheduleName, string recipient, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(culture);
        var body = new StringBuilder();
        body.AppendLine(Text("intro.schedule_missed", culture, flow.FlowKey, scheduleName)).AppendLine();
        body.AppendLine(Text("line.flow", culture, flow.FlowKey));
        body.AppendLine(Text("line.schedule", culture, scheduleName)).AppendLine();
        body.AppendLine(Text("footer", culture));
        return new OutgoingMail(recipient, Text("subject.schedule_missed", culture, flow.FlowKey, scheduleName), body.ToString());
    }

    /// <summary>The address of a run's detail in the web interface (<c>/runs/{id}</c>).</summary>
    public static string Link(string runLinkBase, string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runLinkBase);
        return runLinkBase.TrimEnd('/') + "/runs/" + Uri.EscapeDataString(runId);
    }

    private static string Time(long unixMilliseconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Text(string key, CultureInfo culture, params object[] values) =>
        string.Format(culture, Catalog.GetString(key, culture) ?? key, values);
}
