namespace ArchiveX.Application.Catalog;

/// <summary>Base type for expected catalog failures that the UI can explain to the user.</summary>
public class CatalogException : Exception
{
    public CatalogException()
    {
    }

    public CatalogException(string message)
        : base(message)
    {
    }

    public CatalogException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The referenced entity does not exist.</summary>
public class CatalogNotFoundException : CatalogException
{
    public CatalogNotFoundException()
    {
    }

    public CatalogNotFoundException(string message)
        : base(message)
    {
    }

    public CatalogNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The operation conflicts with existing data (duplicate, still referenced, ...).</summary>
public class CatalogConflictException : CatalogException
{
    public CatalogConflictException()
    {
    }

    public CatalogConflictException(string message)
        : base(message)
    {
    }

    public CatalogConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Moving a collection would make it its own ancestor.</summary>
public class CollectionCycleException : CatalogConflictException
{
    public CollectionCycleException()
    {
    }

    public CollectionCycleException(string message)
        : base(message)
    {
    }

    public CollectionCycleException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
