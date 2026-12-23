// Where the offline copy lives: IndexedDB in the browser, a Map in unit tests. Values are structured-cloneable
// (sealed records, the CryptoKey object, small plain metadata).

export type StoreName = "meta" | "threads" | "attachments" | "queue";

export interface Backend {
  get<T>(store: StoreName, key: string): Promise<T | undefined>;
  put(store: StoreName, key: string, value: unknown): Promise<void>;
  delete(store: StoreName, key: string): Promise<void>;
  keys(store: StoreName): Promise<string[]>;
  /** Removes everything (sign-out, revoked session, policy off, another person). */
  wipe(): Promise<void>;
}

export class MemoryBackend implements Backend {
  private readonly stores = new Map<StoreName, Map<string, unknown>>();

  private s(name: StoreName) {
    let m = this.stores.get(name);
    if (!m) this.stores.set(name, (m = new Map()));
    return m;
  }

  get<T>(store: StoreName, key: string) {
    return Promise.resolve(this.s(store).get(key) as T | undefined);
  }

  put(store: StoreName, key: string, value: unknown) {
    this.s(store).set(key, value);
    return Promise.resolve();
  }

  delete(store: StoreName, key: string) {
    this.s(store).delete(key);
    return Promise.resolve();
  }

  keys(store: StoreName) {
    return Promise.resolve([...this.s(store).keys()]);
  }

  wipe() {
    this.stores.clear();
    return Promise.resolve();
  }
}

const DbName = "bm-offline";
const Stores: StoreName[] = ["meta", "threads", "attachments", "queue"];

function promised<T>(req: IDBRequest<T>): Promise<T> {
  return new Promise((resolve, reject) => {
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error ?? new Error("indexeddb"));
  });
}

export class IndexedDbBackend implements Backend {
  private db: Promise<IDBDatabase> | null = null;

  private open(): Promise<IDBDatabase> {
    this.db ??= new Promise((resolve, reject) => {
      const req = indexedDB.open(DbName, 1);
      req.onupgradeneeded = () => {
        for (const s of Stores) if (!req.result.objectStoreNames.contains(s)) req.result.createObjectStore(s);
      };
      req.onsuccess = () => resolve(req.result);
      req.onerror = () => {
        this.db = null; // tried again at the next use
        reject(req.error ?? new Error("indexeddb"));
      };
    });
    return this.db;
  }

  private async tx(store: StoreName, mode: IDBTransactionMode) {
    return (await this.open()).transaction(store, mode).objectStore(store);
  }

  async get<T>(store: StoreName, key: string) {
    return (await promised((await this.tx(store, "readonly")).get(key))) as T | undefined;
  }

  async put(store: StoreName, key: string, value: unknown) {
    await promised((await this.tx(store, "readwrite")).put(value, key));
  }

  async delete(store: StoreName, key: string) {
    await promised((await this.tx(store, "readwrite")).delete(key));
  }

  async keys(store: StoreName) {
    return ((await promised((await this.tx(store, "readonly")).getAllKeys())) as IDBValidKey[]).map(String);
  }

  async wipe() {
    const db = await this.open();
    const tx = db.transaction(Stores, "readwrite");
    for (const s of Stores) tx.objectStore(s).clear();
    await new Promise<void>((resolve, reject) => {
      tx.oncomplete = () => resolve();
      tx.onerror = () => reject(tx.error ?? new Error("indexeddb"));
    });
  }
}
