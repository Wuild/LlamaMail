namespace LlamaMail.Models;

/// <summary>
/// A keyed object whose instance is retained by the UI while fresh backend
/// snapshots are applied to its observable properties.
/// </summary>
public interface IUiEntity<in T>
{
    void UpdateFrom(T source);
}
