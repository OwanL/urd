// Stores new-chat image bytes across reload without large synchronous storage writes.
export class NewChatImages {
  private db: Promise<IDBDatabase> | null = null;

  async read(id: string): Promise<Blob | undefined> {
    return (await this.request("readonly", (store) => store.get(id))) as Blob | undefined;
  }

  async put(id: string, blob: Blob): Promise<void> {
    await this.request("readwrite", (store) => store.put(blob, id));
  }

  async remove(ids: readonly string[]): Promise<void> {
    if (!ids.length) return;
    await this.request("readwrite", (store) => {
      let last = store.delete(ids[0]!);
      for (const id of ids.slice(1)) last = store.delete(id);
      return last;
    });
  }

  private async request<T>(
    mode: IDBTransactionMode,
    operation: (store: IDBObjectStore) => IDBRequest<T>,
  ): Promise<T> {
    const db = await this.open();
    return new Promise((resolve, reject) => {
      const tx = db.transaction("images", mode);
      const request = operation(tx.objectStore("images"));
      tx.oncomplete = () => resolve(request.result);
      tx.onabort = () => reject(tx.error ?? new Error("Draft image storage was interrupted."));
    });
  }

  private open(): Promise<IDBDatabase> {
    this.db ??= new Promise<IDBDatabase>((resolve, reject) => {
      const request = indexedDB.open("urd.new-chat", 1);
      request.onupgradeneeded = () => request.result.createObjectStore("images");
      request.onsuccess = () => resolve(request.result);
      request.onerror = () =>
        reject(request.error ?? new Error("Draft image storage is unavailable."));
    }).catch((cause: unknown) => {
      this.db = null;
      throw cause;
    });
    return this.db;
  }
}
