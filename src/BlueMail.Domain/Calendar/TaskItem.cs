using BlueMail.Domain.Common;

namespace BlueMail.Domain.Calendar;

/// <summary>
/// A to-do of the user (Outlook "To Do", added on the owner's request): a title with optional notes, due date and
/// importance, optionally made from a mail message (the link opens the conversation).
/// </summary>
public class TaskItem : TenantEntity
{
    public Guid UserId { get; set; }
    public string Title { get; set; } = "";
    public string? Notes { get; set; }

    /// <summary>A calendar date (no time of day), as Outlook shows due dates.</summary>
    public DateOnly? DueDate { get; set; }

    public bool Important { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>The message it was made from (same mailbox owner); its conversation opens from the task.</summary>
    public Guid? MessageId { get; set; }

    public Guid? ThreadId { get; set; }

    /// <summary>Outlook "Categorize": a colour name (the calendar palette), or null.</summary>
    public string? Category { get; set; }

    /// <summary>Outlook task reminder: when to remind the user (shown by the web app while it is open).</summary>
    public DateTimeOffset? ReminderAt { get; set; }

    /// <summary>Outlook "Assign task" (same organisation): on the assigner's task, who it was given to.</summary>
    public Guid? AssignedToId { get; set; }

    /// <summary>On the assignee's copy: who gave it and the assigner's task, which completes with this one.</summary>
    public Guid? AssignedById { get; set; }

    public Guid? OriginTaskId { get; set; }

    /// <summary>Outlook / To Do "Repeat": DAILY, WEEKDAYS, WEEKLY, MONTHLY or YEARLY (needs a due date); null = once.</summary>
    public string? Recurrence { get; set; }

    /// <summary>To Do "Steps": a checklist inside the task, JSON [{ id, title, done }] (at most 50).</summary>
    public string Steps { get; set; } = "[]";

    /// <summary>On the next occurrence: the completed task it follows (unique, so completing twice makes one next task).</summary>
    public Guid? PreviousTaskId { get; set; }

    /// <summary>Outlook task "Start date" (not after the due date).</summary>
    public DateOnly? StartDate { get; set; }

    /// <summary>Outlook task "Status" while open: IN_PROGRESS, WAITING, DEFERRED; null = not started (completed: CompletedAt).</summary>
    public string? Status { get; set; }

    /// <summary>Outlook task "% Complete" (0-100); 100 when completed.</summary>
    public int PercentComplete { get; set; }
}
