ALTER TABLE CatalogInfo ADD COLUMN CatalogPrefix INTEGER NOT NULL DEFAULT 0
    CHECK(typeof(CatalogPrefix) = 'integer' AND CatalogPrefix BETWEEN 0 AND 16777215);
