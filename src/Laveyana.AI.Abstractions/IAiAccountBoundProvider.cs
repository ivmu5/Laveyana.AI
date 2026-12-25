namespace Laveyana.AI.Abstractions;

/// <summary>Declares the exact account binding of an independently registered provider instance.</summary>
/// <remarks>A null binding denotes an accountless instance. Requests must match the binding exactly;
/// credentials never travel in the common request contract.</remarks>
public interface IAiAccountBoundProvider
{
    string? AccountId { get; }
}
