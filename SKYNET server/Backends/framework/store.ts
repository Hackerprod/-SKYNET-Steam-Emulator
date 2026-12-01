// Durable per-module document storage: collection + id -> JSON value (up to 4 MiB per document).

export const store = {
    // Returns the stored value or null.
    get: (collection: string, id: string): any => beDbGet(collection, id),
    put: (collection: string, id: string, value: any): void => beDbPut(collection, id, value),
    delete: (collection: string, id: string): boolean => beDbDelete(collection, id),
    // Rows ordered by id: [{ id, value }].
    list: (collection: string, prefix: string = "", limit: number = 100): any[] => beDbList(collection, prefix, limit)
};
