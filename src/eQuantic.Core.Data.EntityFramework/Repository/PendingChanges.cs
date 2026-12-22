using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace eQuantic.Core.Data.EntityFramework.Repository;

/// <summary>What every unit of work here does with the changes its context has not saved.</summary>
internal static class PendingChanges
{
    /// <summary>
    ///     Forgets every change that was not saved: a changed or removed entity gets its values back, and an added one
    ///     stops being tracked. Kept as unchanged, an added entity would pass for a row the store never had.
    /// </summary>
    public static void Rollback(DbContext context)
    {
        foreach (var entry in context.ChangeTracker.Entries().ToList())
        {
            if (entry.State == EntityState.Added)
            {
                entry.State = EntityState.Detached;
            }
            else
            {
                Undo(entry);
            }
        }
    }

    /// <summary>
    ///     Entity Framework gives a modified entity its values back when it becomes unchanged, but not one that was
    ///     changed and then removed: the change would be found again, and saved.
    /// </summary>
    private static void Undo(EntityEntry entry)
    {
        if (entry.State == EntityState.Deleted)
        {
            entry.CurrentValues.SetValues(entry.OriginalValues);
        }

        entry.State = EntityState.Unchanged;
    }

    /// <summary>
    ///     Sets the changes not saved yet aside, for a store whose bulk operations have to go through
    ///     <c>SaveChanges</c>: they are the caller's to commit, and would be written along. What it returns puts them
    ///     back, over whatever the operation did to the same entities.
    /// </summary>
    public static Action SetAside(DbContext context)
    {
        var pending = context.ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(entry => (Entry: entry, entry.State, Values: Properties(entry)
                .Where(property => entry.State != EntityState.Added && IsChanged(property))
                .Select(property => (Property: property, property.CurrentValue)).ToList()))
            .ToList();

        foreach (var (entry, _, _) in pending)
        {
            Undo(entry);
        }

        return () =>
        {
            // One the operation deleted is no longer tracked, and there is nothing left to change.
            foreach (var (entry, state, values) in pending.Where(change => change.Entry.State != EntityState.Detached))
            {
                foreach (var (property, value) in values)
                {
                    property.CurrentValue = value;
                    property.IsModified = true;
                }

                entry.State = state;
            }
        };
    }

    // The ones inside complex types too, which an entry does not list among its own.
    private static IEnumerable<PropertyEntry> Properties(EntityEntry entry)
    {
        return entry.Properties.Concat(entry.ComplexProperties.SelectMany(Properties));
    }

    private static IEnumerable<PropertyEntry> Properties(ComplexPropertyEntry complex)
    {
        return complex.Properties.Concat(complex.ComplexProperties.SelectMany(Properties));
    }

    // A removed entity has no property marked as modified, whatever was changed in it before.
    private static bool IsChanged(PropertyEntry property)
    {
        return property.IsModified
               || !property.Metadata.GetValueComparer().Equals(property.CurrentValue, property.OriginalValue);
    }

    /// <summary>
    ///     Prepares the entities of a conflict to be saved again over what the store holds now.
    /// </summary>
    /// <returns>
    ///     Whether saving again can end differently. It cannot when a changed row is gone, or when the store holds
    ///     exactly what the entity was read with: the conflict is then the caller's to handle.
    /// </returns>
    public static bool TakeStoredValues(DbUpdateConcurrencyException conflict)
    {
        var changed = false;
        foreach (var entry in conflict.Entries)
        {
            var stored = entry.GetDatabaseValues();
            if (stored is null)
            {
                if (entry.State != EntityState.Deleted)
                {
                    return false;
                }

                // Somebody else removed it first, which is what this save wanted.
                entry.State = EntityState.Detached;
                changed = true;
                continue;
            }

            changed |= stored.Properties.Any(property =>
                !property.GetValueComparer().Equals(entry.OriginalValues[property], stored[property]));
            entry.OriginalValues.SetValues(stored);
        }

        return changed;
    }
}
