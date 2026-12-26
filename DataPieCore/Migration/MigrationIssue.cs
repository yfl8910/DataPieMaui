using System.Collections.Generic;

namespace DataPieCore;

/// <summary>What a migration message is about, in the order in which the results are listed.</summary>
public enum MigrationKind { Default, Index, Table, View, Procedure, Trigger, Other }

public enum MigrationOutcome { Skipped, Partial, Different, Omitted, Review }

/// <summary>An object that was not converted, or that differs from its source. The reasons are in English; see <see cref="MigrationMessages"/>.</summary>
/// <param name="SkippedParts">For a procedure that was converted in part, the number of statements left out.</param>
public sealed record MigrationIssue(MigrationKind Kind, string Name, MigrationOutcome Outcome, IReadOnlyList<string> Reasons, int SkippedParts = 0)
{
    public MigrationIssue(MigrationKind kind, string name, MigrationOutcome outcome, string reason) : this(kind, name, outcome, [reason]) { }

    /// <summary>The message as it is written to script files.</summary>
    public override string ToString() => $"{Name}: {MigrationMessages.Name(Outcome).English.ToLowerInvariant()}; {string.Join(" | ", Reasons)}";
}
