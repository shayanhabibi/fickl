/// <reference lib="esnext.disposable" preserve="true" />

export type Nullable<T> = T | null | undefined;

/** The string keys of `T` whose property type is assignable to `R`: `Fickl.Core.keyof<'T, 'R>`. */
export type KeysOfType<T, R> = { [K in keyof T]-?: T[K] extends R ? K : never }[keyof T] & string;

/** The members a typed array shares with `Array`, which is all an F# array of numbers can rely on. */
export interface NumericArray<T> extends Iterable<T> {
  readonly length: number;
  [index: number]: T;
  every(predicate: (value: T, index: number, array: this) => unknown, thisArg?: any): boolean;
  fill(value: T, start?: number, end?: number): this;
  filter(predicate: (value: T, index: number, array: this) => unknown, thisArg?: any): this;
  find(predicate: (value: T, index: number, array: this) => unknown, thisArg?: any): T | undefined;
  findIndex(predicate: (value: T, index: number, array: this) => unknown, thisArg?: any): number;
  forEach(callbackfn: (value: T, index: number, array: this) => void, thisArg?: any): void;
  indexOf(searchElement: T, fromIndex?: number): number;
  join(separator?: string): string;
  lastIndexOf(searchElement: T, fromIndex?: number): number;
  reduce(callbackfn: (previousValue: T, currentValue: T, currentIndex: number, array: this) => T): T;
  reduce(callbackfn: (previousValue: T, currentValue: T, currentIndex: number, array: this) => T, initialValue: T): T;
  reduce<U>(callbackfn: (previousValue: U, currentValue: T, currentIndex: number, array: this) => U, initialValue: U): U;
  reduceRight(callbackfn: (previousValue: T, currentValue: T, currentIndex: number, array: this) => T): T;
  reduceRight(callbackfn: (previousValue: T, currentValue: T, currentIndex: number, array: this) => T, initialValue: T): T;
  reduceRight<U>(callbackfn: (previousValue: U, currentValue: T, currentIndex: number, array: this) => U, initialValue: U): U;
  reverse(): this;
  slice(start?: number, end?: number): this;
  some(predicate: (value: T, index: number, array: this) => unknown, thisArg?: any): boolean;
  sort(compareFn?: (a: T, b: T) => number): this;
}

/**
 * An F# array. Only numbers and bigints can be stored in a typed array, so an array of any other
 * element type is also a plain `T[]`, which TS functions and properties declared `T[]` accept.
 * `MutableArray<any>` is `any`, as its elements may be numbers or not. The intersection keeps a
 * generic `MutableArray<T>` usable as a `NumericArray<T>`.
 */
export type MutableArray<T> = NumericArray<T> & (0 extends (1 & T) ? any : [T] extends [number | bigint] ? unknown : T[]);

// Don't change, this corresponds to DateTimeKind.Kind enum values in .NET
export const DateTimeKind = {
  Unspecified: 0,
  Utc: 1,
  Local: 2,
} as const;

export type DateTimeKind = typeof DateTimeKind[keyof typeof DateTimeKind];

export interface IDateTime extends Date {
  kind?: DateTimeKind;
}

export interface IDateTimeOffset extends Date {
  offset?: number;
}

export interface IComparable<T> extends IEquatable<T> {
  CompareTo(x: T): number;
}

export interface IEquatable<T> {
  Equals(x: T): boolean;
}

export interface IHashable {
  GetHashCode(): number;
}

export interface IDisposable {
  Dispose(): void;
  [Symbol.dispose]?(): void;
}

export interface IAsyncDisposable {
  DisposeAsync(): PromiseLike<void>;
  [Symbol.asyncDispose]?(): PromiseLike<void>;
}

export const disposeSymbol: typeof Symbol.dispose = Symbol.dispose ?? Symbol.for("Symbol.dispose") as typeof Symbol.dispose;
export const asyncDisposeSymbol: typeof Symbol.asyncDispose = Symbol.asyncDispose ?? Symbol.for("Symbol.asyncDispose") as typeof Symbol.asyncDispose;

export function createDisposable(dispose: () => void): IDisposable & Disposable {
  return { Dispose: dispose, [disposeSymbol]() { this.Dispose(); } };
}

// As on .NET, Compare and Equals accept null, so F# code compiled with nullable reference types can pass
// the `T | null` that those signatures give it
export interface IComparer<T> {
  Compare(x: T | null, y: T | null): number;
}

export interface IEqualityComparer<T> {
  Equals(x: T | null, y: T | null): boolean;
  GetHashCode(x: T): number;
}

export interface ICollection<T> extends IEnumerable<T> {
  readonly Count: number;
  readonly IsReadOnly: boolean;
  Add(item: T): void;
  Clear(): void;
  Contains(item: T): boolean;
  CopyTo(array: MutableArray<T>, arrayIndex: number): void;
  Remove(item: T): boolean;
}

// fickl: set by enableNativeErrors (--nativeErrors)
let nativeErrors = false;

type CaptureStackTrace = (target: object, constructorOpt?: Function) => void;

// fickl: an inner exception is also the `cause` of a native Error, so JS tools show the chain. It is non-enumerable,
// as on an Error, so record equality and printing ignore it.
function setCause(self: object, innerException: unknown) {
  if (innerException != null) {
    Object.defineProperty(self, "cause", { value: innerException, writable: true, configurable: true });
  }
}

// fickl: gives an exception the `stack` of a native Error, non-enumerable like `cause`
function captureStack(self: object, constructorOpt: Function | undefined) {
  const capture = (Error as unknown as { captureStackTrace?: CaptureStackTrace }).captureStackTrace;
  if (typeof capture === "function") {
    capture(self, constructorOpt);
  } else {
    Object.defineProperty(self, "stack", { value: new Error((self as { message?: string }).message).stack, writable: true, configurable: true });
  }
}

// Exception is intentionally not derived from Error, for performance reasons (see #2160):
// a native Error captures a stack trace when it is constructed.
// fickl: --nativeErrors calls enableNativeErrors, which puts Error.prototype under Exception.prototype
// and makes the constructor capture a stack trace.
export class Exception {
  public message: string;
  public stack?: string;
  // Typed non-nullable to match how Fable models .NET reference types: nullability
  // annotations are erased, so consumers (and `get_InnerException`) see `Exception`.
  // At runtime this is `undefined` when no inner exception was provided, just like
  // a `defaultOf()` value, which is fine for code that reads `.InnerException`.
  public innerException!: Exception;
  // fickl: the inner exception, under the name a JS Error gives it. Only declared, so it is absent without one.
  declare public cause?: unknown;

  constructor(msg?: string, innerException?: Exception | null) {
    this.message = msg ?? "";
    this.innerException = innerException as Exception;
    setCause(this, innerException);
    if (nativeErrors) {
      captureStack(this, new.target);
    }
  }

  toString() {
    return this.message;
  }
}

/** fickl: makes every Exception, and so every F# exception, a JS Error: `instanceof Error` holds for it, and it has
 * a `stack`. Compiled code calls it under --nativeErrors. It affects the whole
 * program, including Exceptions created earlier, which then have no stack. Calling it again does nothing. */
export function enableNativeErrors(): void {
  if (!nativeErrors) {
    nativeErrors = true;
    Object.setPrototypeOf(Exception.prototype, Error.prototype);
  }
}

/** fickl: the base of an F# exception declared with [<Fickl.Core.JsError>]: a native Error subclass with the
 * fields of Exception, whose inner exception is also its `cause`. */
export class ErrorException extends Error {
  public innerException!: Exception;

  constructor(msg?: string, innerException?: Exception | null) {
    super();
    this.message = msg ?? "";
    this.innerException = innerException as Exception;
    setCause(this, innerException);
  }

  override toString() {
    return this.message;
  }
}

/** fickl: the Message of a caught value: its `message`, or `String(e)` for a thrown value that is not an object,
 * such as a string or `undefined`. */
export function exceptionMessage(e: unknown): string {
  return (typeof e === "object" && e !== null) || typeof e === "function"
    ? (e as { message: string }).message
    : String(e);
}

/** fickl: the InnerException of a caught value: the inner exception of an F# exception, or the `cause` of a JS error */
export function innerException(e: unknown): Exception {
  const error = e as { innerException?: Exception, cause?: unknown } | null | undefined;
  return (error?.innerException ?? error?.cause) as Exception;
}

/** fickl: follows the inner exceptions to the first one, as .NET does: an AggregateException is followed only while
 * it holds a single error. */
export function getBaseException(e: Exception): Exception {
  if (isAggregateException(e)) {
    let last: unknown = e;
    while (isAggregateException(last) && (last as AggregateException).errors.length === 1) {
      last = (last as AggregateException).errors[0];
    }
    return last as Exception;
  }
  let last = e;
  for (let inner = innerException(last); inner != null; inner = innerException(last)) {
    last = inner;
  }
  return last;
}

/** fickl: System.AggregateException, shaped like a JS AggregateError: InnerExceptions is `errors`. As on .NET, the
 * messages of the errors are appended to the message and the first error is the InnerException. */
export class AggregateException extends Exception {
  public readonly errors: Exception[];

  constructor(msg?: string | null, errors?: Iterable<Exception> | null) {
    const inner = errors == null ? [] : Array.from(errors);
    super(inner.reduce((m, e) => `${m} (${exceptionMessage(e)})`, msg ?? "One or more errors occurred."), inner[0]);
    this.errors = inner;
  }
}

/** fickl: the type test of AggregateException, which a JS AggregateError (ES2021) also passes */
export function isAggregateException(x: unknown): boolean {
  const nativeError = (globalThis as { AggregateError?: Function }).AggregateError;
  return x instanceof AggregateException || (nativeError != null && x instanceof nativeError);
}

export function throwOptionHasNoValue(): never {
  throw new Exception("Option has no value");
}

export function isException(x: any) {
  return x instanceof Exception || x instanceof Error;
}

export function isPromise(x: any) {
  return x instanceof Promise;
}

/** Rejects opaque thenable payloads before native async resolution can change their value or type.
 * Payloads must keep their then property stable until native resolution, which can read an accessor again.
 */
export function ensureResolvedAsyncValue<T>(value: T): T {
  if (value != null && (typeof value === "object" || typeof value === "function")
    && typeof (value as { then?: unknown }).then === "function") {
    throw new TypeError("Native async payloads must be resolved values; await promises before yielding or returning");
  }
  return value;
}

/** Checks delegated payloads before native async iteration adopts them, preserving the iterator protocol. */
export function ensureResolvedAsyncIterable<T>(source: Iterable<T> | AsyncIterable<T>, checkReturn: boolean): AsyncIterable<T> {
  return {
    [Symbol.asyncIterator](): AsyncIterator<T, unknown, unknown> {
      const asyncMethod = (source as AsyncIterable<T>)[Symbol.asyncIterator];
      const isAsync = asyncMethod != null;
      const method = isAsync ? asyncMethod : (source as Iterable<T>)[Symbol.iterator];
      const iterator = Reflect.apply(method, source, []) as Iterator<T, unknown, unknown> | AsyncIterator<T, unknown, unknown>;
      const isObject = (value: unknown): value is object => value != null && (typeof value === "object" || typeof value === "function");
      if (!isObject(iterator)) {
        throw new TypeError("Iterator must be an object");
      }
      const next = iterator.next;

      const closeAfterFailure = async (): Promise<void> => {
        const close = iterator.return;
        if (close != null) {
          const raw = Reflect.apply(close, iterator, []);
          const result = isAsync ? await raw : raw;
          if (!isObject(result)) {
            throw new TypeError("Iterator result must be an object");
          }
        }
      };

      const invoke = async (method: Function, args: unknown[], closeSyncOnFailure: boolean): Promise<IteratorResult<T, unknown>> => {
        let done = false;
        let validationFailed = false;
        try {
          const raw = Reflect.apply(method, iterator, args);
          const result = isAsync ? await raw : raw;
          if (!isObject(result)) {
            throw new TypeError("Iterator result must be an object");
          }
          done = Boolean((result as IteratorResult<T, unknown>).done);
          let value = (result as IteratorResult<T, unknown>).value;
          if (!done || checkReturn) {
            try {
              ensureResolvedAsyncValue(value);
            } catch (error) {
              validationFailed = true;
              throw error;
            }
          }
          if (!isAsync) {
            value = await value;
          }
          return done ? { done: true, value } : { done: false, value: value as T };
        } catch (error) {
          // Async-from-sync next/throw close on abrupt completion; async next failures do not.
          // Our terminal validation runs after completion and must not close an already finished source.
          if (validationFailed ? !done : !isAsync && closeSyncOnFailure) {
            try {
              await closeAfterFailure();
            } catch {
              // IteratorClose preserves the original abrupt completion when cleanup also fails.
            }
          }
          throw error;
        }
      };

      // `return` reads as undefined when the source has none, which iteration treats as absent.
      // exactOptionalPropertyTypes has no way to type an optional getter, hence the assertion.
      return {
        next: (...args: [] | [unknown]) => invoke(next, args, true),
        get return() {
          const close = iterator.return;
          return close == null ? undefined : (...args: unknown[]) => invoke(close, args, false);
        },
        get throw() {
          const raise = iterator.throw;
          if (raise != null) {
            return (...args: unknown[]) => invoke(raise, args, true);
          }
          return async () => {
            // Missing throw closes without inspecting the close result's done or value properties.
            const close = iterator.return;
            if (close != null) {
              const raw = Reflect.apply(close, iterator, []);
              const result = isAsync ? await raw : raw;
              if (!isObject(result)) {
                throw new TypeError("Iterator result must be an object");
              }
            }
            throw new TypeError("Iterator does not provide a throw method");
          };
        },
      } as AsyncIterator<T, unknown, unknown>;
    },
  };
}

export function ensureErrorOrException(e: any): any {
  // Exceptionally admitting promises as errors for compatibility with React.suspense (see #3298)
  return (isException(e) || isPromise(e)) ? e : new Exception(String(e));
}

/** fickl: a callable interface's function, with the properties, accessors and methods of an object literal */
export function callableObject<F extends Function, P extends object>(f: F, properties: P & ThisType<F & P>): F & P {
  return Object.defineProperties(f, Object.getOwnPropertyDescriptors(properties)) as F & P;
}

/** fickl: an erased union's tuple without the None values ending it, which are its optional elements */
export function trimOptionalElements<T extends unknown[]>(values: T, required: number): T {
  const elements: unknown[] = values;
  let length = elements.length;
  while (length > required && elements[length - 1] === undefined) {
    length--;
  }
  elements.length = length;
  return values;
}

export function isArrayLike<T>(x: T | ArrayLike<T> | Iterable<T>): x is T[] {
  return Array.isArray(x) || ArrayBuffer.isView(x);
}

export function isMutableArray<T>(x: T | ArrayLike<T> | Iterable<T>): x is MutableArray<T> {
  return Array.isArray(x) || ArrayBuffer.isView(x);
}

export function isIterable<T>(x: T | ArrayLike<T> | Iterable<T>): x is Iterable<T> {
  return x != null && typeof x === "object" && Symbol.iterator in x;
}

export function isEnumerable<T>(x: T | Iterable<T>): x is IEnumerable<T> {
  return x != null && typeof (x as IEnumerable<T>).GetEnumerator === "function"
}

export function isComparer<T>(x: T | IComparer<T>): x is IComparer<T> {
  return x != null && typeof (x as IComparer<T>).Compare === "function";
}

export function isComparable<T>(x: T | IComparable<T>): x is IComparable<T> {
  return x != null && typeof (x as IComparable<T>).CompareTo === "function";
}

export function isEquatable<T>(x: T | IEquatable<T>): x is IEquatable<T> {
  return x != null && typeof (x as IEquatable<T>).Equals === "function";
}

export function isHashable<T>(x: T | IHashable): x is IHashable {
  return x != null && typeof (x as IHashable).GetHashCode === "function";
}

export function isDisposable<T>(x: T | IDisposable): x is IDisposable {
  return x != null && typeof (x as IDisposable).Dispose === "function";
}

export function disposeSafe(x: any) {
  if (x == null) {
    return;
  }
  const dispose = x.Dispose;
  if (typeof dispose === "function") {
    Reflect.apply(dispose, x, []);
  } else {
    const nativeDispose = x[disposeSymbol];
    if (typeof nativeDispose === "function") {
      Reflect.apply(nativeDispose, x, []);
    }
  }
}

export async function disposeAsyncSafe(x: any): Promise<void> {
  if (x == null) {
    return;
  }
  const disposeAsync = x.DisposeAsync;
  if (typeof disposeAsync === "function") {
    await Reflect.apply(disposeAsync, x, []);
  } else {
    const nativeDisposeAsync = x[asyncDisposeSymbol];
    if (typeof nativeDisposeAsync === "function") {
      await Reflect.apply(nativeDisposeAsync, x, []);
    } else {
      disposeSafe(x);
    }
  }
}

export function defaultOf<T>(): T {
  return null as T;
}

// Debug builds store the F# full name of a union, record or exception under this key of its class.
// A hot-module reload evaluates the module again, so one F# type gets a second class object.
export const typeIdSymbol: unique symbol = Symbol.for("fickl.type.id");

export function sameConstructor<T>(x: T, y: T) {
  const xCons = Object.getPrototypeOf(x)?.constructor;
  const yCons = Object.getPrototypeOf(y)?.constructor;
  if (xCons === yCons) {
    return true;
  }
  const xId = xCons?.[typeIdSymbol];
  return xId !== undefined && xId === yCons?.[typeIdSymbol];
}

export interface IEnumerator<T> extends IDisposable {
  ["System.Collections.Generic.IEnumerator`1.get_Current"](): T;
  ["System.Collections.IEnumerator.get_Current"](): T;
  ["System.Collections.IEnumerator.MoveNext"](): boolean;
  ["System.Collections.IEnumerator.Reset"](): void;
  Dispose(): void;
}

export interface IEnumerable<T> extends Iterable<T> {
  GetEnumerator(): IEnumerator<T>;
  "System.Collections.IEnumerable.GetEnumerator"(): IEnumerator<any>;
}

export class Enumerable<T> implements IEnumerable<T> {
  private en: IEnumerator<T>;
  private closed = false;
  constructor(en: IEnumerator<T>) { this.en = en; }
  public GetEnumerator(): IEnumerator<T> { return this.en; }
  public "System.Collections.IEnumerable.GetEnumerator"(): IEnumerator<any> { return this.en; }
  [Symbol.iterator]() {
    return this;
  }
  next() {
    if (this.closed) { return { done: true, value: undefined } as IteratorResult<T>; }
    try {
      const hasNext = this.en["System.Collections.IEnumerator.MoveNext"]();
      const current = hasNext ? this.en["System.Collections.Generic.IEnumerator`1.get_Current"]() : undefined;
      if (!hasNext) { this.return(); }
      return { done: !hasNext, value: current } as IteratorResult<T>;
    } catch (error) {
      this.return();
      throw error;
    }
  }
  return(value?: unknown): IteratorResult<T> {
    if (!this.closed) {
      this.closed = true;
      disposeSafe(this.en);
    }
    return { done: true, value } as IteratorResult<T>;
  }
}

export class Enumerator<T> implements IEnumerator<T>, Disposable {
  private current: T = defaultOf();
  private iter: Iterator<T>;
  private disposed = false;
  private completed = false;
  constructor(iter: Iterator<T>) { this.iter = iter; }
  public ["System.Collections.Generic.IEnumerator`1.get_Current"]() {
    return this.current;
  }
  public ["System.Collections.IEnumerator.get_Current"]() {
    return this.current;
  }
  public ["System.Collections.IEnumerator.MoveNext"]() {
    const cur = this.iter.next();
    this.completed ||= !!cur.done;
    this.current = cur.value;
    return !cur.done;
  }
  public ["System.Collections.IEnumerator.Reset"]() {
    throw new Exception("JS iterators cannot be reset");
  }
  public Dispose() {
    if (!this.disposed) {
      this.disposed = true;
      if (!this.completed) { this.iter.return?.(); }
    }
  }
  public [disposeSymbol]() {
    this.Dispose();
  }
}

export function toEnumerable<T>(e: IEnumerable<T> | Iterable<T>): IEnumerable<T> {
  if (isEnumerable(e)) { return e; }
  else { return new Enumerable(new Enumerator(e[Symbol.iterator]())); }
}

// Walks an array by index: the iterator protocol allocates a result object per element
export class ArrayEnumerator<T> implements IEnumerator<T> {
  private readonly array: ArrayLike<T>;
  private current: T = defaultOf();
  private index = -1;
  constructor(array: ArrayLike<T>) { this.array = array; }
  public ["System.Collections.Generic.IEnumerator`1.get_Current"]() {
    return this.current;
  }
  public ["System.Collections.IEnumerator.get_Current"]() {
    return this.current;
  }
  public ["System.Collections.IEnumerator.MoveNext"]() {
    const i = ++this.index;
    if (i < this.array.length) {
      this.current = this.array[i]!;
      return true;
    }
    this.current = defaultOf();
    return false;
  }
  public ["System.Collections.IEnumerator.Reset"]() {
    this.index = -1;
    this.current = defaultOf();
  }
  public Dispose() {
    return;
  }
}

export function getEnumerator<T>(e: IEnumerable<T> | Iterable<T>): IEnumerator<T> {
  if (isEnumerable(e)) { return e.GetEnumerator(); }
  else if (Array.isArray(e)) { return new ArrayEnumerator(e); }
  else { return new Enumerator(e[Symbol.iterator]()); }
}

export function toIterator<T>(en: IEnumerator<T>): Iterator<T> {
  return new Enumerable(en);
}

export function enumerableToIterator<T>(e: IEnumerable<T> | Iterable<T>): Iterator<T> {
  return toIterator(toEnumerable(e).GetEnumerator());
}

export interface ISet<T> {
  add(value: T): ISet<T>;
  clear(): void;
  delete(value: T): boolean;
  forEach(callbackfn: (value: T, value2: T, set: ISet<T>) => void, thisArg?: any): void;
  has(value: T): boolean;
  readonly size: number;

  [Symbol.iterator](): Iterator<T>;
  entries(): Iterable<[T, T]>;
  keys(): Iterable<T>;
  values(): Iterable<T>;
}

export interface IMapOrWeakMap<K, V> {
  delete(key: K): boolean;
  get(key: K): V | undefined;
  has(key: K): boolean;
  set(key: K, value: V): IMapOrWeakMap<K, V>;
}

/** What reading a dictionary needs: a native Map or ReadonlyMap, a Dictionary or an F# Map. */
export interface IReadOnlyMap<K, V> {
  get(key: K): V | undefined;
  has(key: K): boolean;
  readonly size: number;

  forEach(callbackfn: (value: V, key: K, map: IReadOnlyMap<K, V>) => void, thisArg?: any): void;
  [Symbol.iterator](): Iterator<[K, V]>;
  entries(): Iterable<[K, V]>;
  keys(): Iterable<K>;
  values(): Iterable<V>;
}

export interface IMap<K, V> extends IMapOrWeakMap<K, V> {
  clear(): void;
  set(key: K, value: V): IMap<K, V>;

  forEach(callbackfn: (value: V, key: K, map: IMap<K, V>) => void, thisArg?: any): void;
  readonly size: number;

  [Symbol.iterator](): Iterator<[K, V]>;
  entries(): Iterable<[K, V]>;
  keys(): Iterable<K>;
  values(): Iterable<V>;
}

export class Comparer<T> implements IComparer<T> {
  public Compare: (x: T, y: T) => number;

  constructor(f?: (x: T, y: T) => number) {
    this.Compare = f || compare;
  }
}

export function comparerFromEqualityComparer<T>(comparer: IEqualityComparer<T>): IComparer<T> {
  // Sometimes IEqualityComparer also implements IComparer
  if (isComparer(comparer)) {
    return new Comparer<T>((comparer as any as IComparer<T>).Compare);
  } else {
    return new Comparer<T>((x: T, y: T) => {
      const xhash = comparer.GetHashCode(x);
      const yhash = comparer.GetHashCode(y);
      if (xhash === yhash) {
        return comparer.Equals(x, y) ? 0 : -1;
      } else {
        return xhash < yhash ? -1 : 1;
      }
    });
  }
}

export function assertEqual<T>(actual: T, expected: T, msg?: string): void {
  if (!equals(actual, expected)) {
    throw Object.assign(new Exception(msg || `Expected: ${expected} - Actual: ${actual}`), {
      actual,
      expected,
    });
  }
}

export function assertNotEqual<T>(actual: T, expected: T, msg?: string): void {
  if (equals(actual, expected)) {
    throw Object.assign(new Exception(msg || `Expected: ${expected} - Actual: ${actual}`), {
      actual,
      expected,
    });
  }
}

export class Lazy<T> {
  private factory: () => T;
  private isValueCreated: boolean;

  private createdValue?: T;

  constructor(factory: () => T) {
    this.factory = factory;
    this.isValueCreated = false;
  }

  get Value() {
    if (!this.isValueCreated) {
      this.createdValue = this.factory();
      this.isValueCreated = true;
    }
    return this.createdValue;
  }

  get IsValueCreated() {
    return this.isValueCreated;
  }
}

export function lazyFromValue<T>(v: T) {
  return new Lazy(() => v);
}

export function padWithZeros(i: number, length: number) {
  return i.toString(10).padStart(length, "0");
}

export function padLeftAndRightWithZeros(i: number, lengthLeft: number, lengthRight: number) {
  return i.toString(10).padStart(lengthLeft, "0").padEnd(lengthRight, "0");
}

export function dateOffset(date: IDateTime | IDateTimeOffset): number {
  const date1 = date as IDateTimeOffset;
  return typeof date1.offset === "number"
    ? date1.offset
    : ((date as IDateTime).kind === DateTimeKind.Utc
      ? 0 : date.getTimezoneOffset() * -60_000);
}

export function int16ToString(i: number, radix?: number) {
  i = i < 0 && radix != null && radix !== 10 ? 0xFFFF + i + 1 : i;
  return i.toString(radix);
}

export function int32ToString(i: number, radix?: number) {
  i = i < 0 && radix != null && radix !== 10 ? 0xFFFFFFFF + i + 1 : i;
  return i.toString(radix);
}

export function int64ToString(i: bigint, radix?: number) {
  i = i < 0 && radix != null && radix !== 10 ? 0xFFFFFFFFFFFFFFFFn + i + 1n : i;
  return i.toString(radix);
}

export abstract class ObjectRef {
  public static id(o: any) {
    if (!ObjectRef.idMap.has(o)) {
      ObjectRef.idMap.set(o, ++ObjectRef.count);
    }
    return ObjectRef.idMap.get(o);
  }
  private static idMap = new WeakMap();
  private static count = 0;
}

/** System.StringComparer.Ordinal: JavaScript compares and orders strings by UTF-16 code unit. */
export const ordinalStringComparer = {
  Equals: (x: string, y: string): boolean => x === y,
  GetHashCode: (x: string): number => stringHash(x),
  Compare: (x: string, y: string): number => (x < y ? -1 : x > y ? 1 : 0),
};

export function stringHash(s: string) {
  let i = 0;
  let h = 5381;
  const len = s.length;
  while (i < len) {
    h = (h * 33) ^ s.charCodeAt(i++);
  }
  return h;
}

export function numberHash(x: number) {
  return x * 2654435761 | 0;
}

export function bigintHash(x: bigint) {
  return stringHash(x.toString(32));
}

// From https://stackoverflow.com/a/37449594
export function combineHashCode(h1: number, h2: number): number {
  return ((h1 << 5) + h1) ^ h2;
}

export function combineHashCodes(hashes: ArrayLike<number>) {
  let h1 = 0;
  const len = hashes.length;
  for (let i = 0; i < len; i++) {
    h1 = combineHashCode(h1, hashes[i]!);
  }
  return h1;
}

export function physicalHash<T>(x: T): number {
  if (x == null) {
    return 0;
  }
  switch (typeof x) {
    case "boolean":
      return x ? 1 : 0;
    case "number":
      return numberHash(x);
    case "bigint":
      return bigintHash(x);
    case "string":
      return stringHash(x);
    default:
      return numberHash(ObjectRef.id(x));
  }
}

export function identityHash<T>(x: T): number {
  if (isHashable(x)) {
    return x.GetHashCode();
  } else {
    return physicalHash(x);
  }
}

export function dateHash(x: Date): number {
  return x.getTime();
}

export function arrayHash<T>(x: ArrayLike<T>): number {
  let h = 0;
  for (let i = 0; i < x.length; i++) {
    h = combineHashCode(h, structuralHash(x[i]));
  }
  return h;
}

export function structuralHash<T>(x: T): number {
  if (x == null) {
    return 0;
  }
  switch (typeof x) {
    case "boolean":
      return x ? 1 : 0;
    case "number":
      return numberHash(x);
    case "bigint":
      return bigintHash(x);
    case "string":
      return stringHash(x);
    default: {
      if (isHashable(x)) {
        return x.GetHashCode();
      } else if (isArrayLike(x)) {
        return arrayHash(x);
      } else if (x instanceof Date) {
        return dateHash(x);
      } else if (Object.getPrototypeOf(x)?.constructor === Object) {
        // TODO: check call-stack to prevent cyclic objects?
        // Snapshot values before user hashing can mutate the object.
        const values = Object.values(x);
        let hash = 0;
        for (let i = 0; i < values.length; i++) {
          hash = combineHashCode(hash, structuralHash(values[i]));
        }
        return hash;
      } else {
        // Classes don't implement GetHashCode by default, but must use identity hashing
        return numberHash(ObjectRef.id(x));
        // return stringHash(String(x));
      }
    }
  }
}

// Intended for custom numeric types, like long or decimal
export function fastStructuralHash<T>(x: T): number {
  return stringHash(String(x));
}

// Intended for declared types that may or may not implement GetHashCode
export function safeHash<T>(x: T): number {
  // return x == null ? 0 : isHashable(x) ? x.GetHashCode() : numberHash(ObjectRef.id(x));
  return identityHash(x);
}

export function equalArraysWith<T>(x: Nullable<ArrayLike<T>>, y: Nullable<ArrayLike<T>>, eq: (x: T, y: T) => boolean): boolean {
  if (x == null) { return y == null; }
  if (y == null) { return false; }
  if (x.length !== y.length) { return false; }
  for (let i = 0; i < x.length; i++) {
    if (!eq(x[i]!, y[i]!)) { return false; }
  }
  return true;
}

export function equalArrays<T>(x: Nullable<ArrayLike<T>>, y: Nullable<ArrayLike<T>>): boolean {
  return equalArraysWith(x, y, equals);
}

function equalObjects(x: { [k: string]: any }, y: { [k: string]: any }): boolean {
  const xKeys = Object.keys(x);
  const yKeys = Object.keys(y);
  if (xKeys.length !== yKeys.length) {
    return false;
  }
  xKeys.sort();
  yKeys.sort();
  for (let i = 0; i < xKeys.length; i++) {
    if (xKeys[i] !== yKeys[i] || !equals(x[xKeys[i]!], y[yKeys[i]!])) {
      return false;
    }
  }
  return true;
}

export function physicalEquals<T>(x: T, y: T): boolean {
  return x === y;
}

export function equals<T>(x: Nullable<T>, y: Nullable<T>): boolean {
  if (x === y) {
    return true;
  } else if (x == null) {
    return y == null;
  } else if (y == null) {
    return false;
  } else if (isEquatable(x)) {
    return x.Equals(y);
  } else if (isArrayLike(x)) {
    return isArrayLike(y) && equalArrays(x, y);
  } else if (typeof x !== "object") {
    return false;
  } else if (x instanceof Date) {
    return (y instanceof Date) && compareDates(x, y) === 0;
  } else {
    return Object.getPrototypeOf(x)?.constructor === Object && equalObjects(x, y);
  }
}

export function compareDates(x: Date | IDateTime | IDateTimeOffset, y: Date | IDateTime | IDateTimeOffset) {
  let xtime;
  let ytime;

  // DateTimeOffset and DateTime deals with equality differently.
  if ("offset" in x && "offset" in y) {
    xtime = x.getTime();
    ytime = y.getTime();
  } else {
    xtime = x.getTime() + dateOffset(x);
    ytime = y.getTime() + dateOffset(y);
  }

  return xtime === ytime ? 0 : (xtime < ytime ? -1 : 1);
}

export function comparePrimitives<T>(x: T, y: T): number {
  if (x === y) { return 0; }
  if (x < y) { return -1; }
  if (x > y) { return 1; }
  // Neither equal nor ordered: at least one operand is NaN.
  // Match .NET Double.CompareTo: NaN equals NaN and is less than any other value.
  return Number.isNaN(x as unknown) ? (Number.isNaN(y as unknown) ? 0 : -1) : 1;
}

export function compareArraysWith<T>(x: ArrayLike<T>, y: ArrayLike<T>, comp: (x: T, y: T) => number): number {
  if (x == null) { return y == null ? 0 : 1; }
  if (y == null) { return -1; }
  if (x.length !== y.length) {
    return x.length < y.length ? -1 : 1;
  }
  for (let i = 0, j = 0; i < x.length; i++) {
    j = comp(x[i]!, y[i]!);
    if (j !== 0) { return j; }
  }
  return 0;
}

export function compareArrays<T>(x: ArrayLike<T>, y: ArrayLike<T>): number {
  return compareArraysWith(x, y, compare);
}

function compareObjects(x: { [k: string]: any }, y: { [k: string]: any }): number {
  const xKeys = Object.keys(x);
  const yKeys = Object.keys(y);
  if (xKeys.length !== yKeys.length) {
    return xKeys.length < yKeys.length ? -1 : 1;
  }
  xKeys.sort();
  yKeys.sort();
  for (let i = 0, j = 0; i < xKeys.length; i++) {
    const key = xKeys[i]!;
    if (key !== yKeys[i]) {
      return key < yKeys[i]! ? -1 : 1;
    } else {
      j = compare(x[key], y[key]);
      if (j !== 0) { return j; }
    }
  }
  return 0;
}

export function compare<T>(x: T, y: T): number {
  if (x === y) {
    return 0;
  } else if (x == null) {
    return y == null ? 0 : -1;
  } else if (y == null) {
    return 1;
  } else if (isComparable(x)) {
    return x.CompareTo(y);
  } else if (isArrayLike(x)) {
    return isArrayLike(y) ? compareArrays(x, y) : -1;
  } else if (typeof x !== "object") {
    return comparePrimitives(x, y);
  } else if (x instanceof Date) {
    return y instanceof Date ? compareDates(x, y) : -1;
  } else {
    return Object.getPrototypeOf(x)?.constructor === Object ? compareObjects(x, y) : -1;
  }
}

export function min<T>(comparer: (x: T, y: T) => number, x: T, y: T) {
  return comparer(x, y) < 0 ? x : y;
}

export function max<T>(comparer: (x: T, y: T) => number, x: T, y: T) {
  return comparer(x, y) < 0 ? y : x;
}

export function clamp<T>(comparer: (x: T, y: T) => number, value: T, min: T, max: T) {
  return (comparer(value, min) < 0) ? min : (comparer(value, max) > 0) ? max : value;
}

export function createAtom<T>(value: T): (<Args extends [] | [T]>(...args: Args) => Args extends [] ? T : void) {
  let atom = value;
  return (...args) => {
    if (args.length === 0) {
      return atom as any;
    } else {
      atom = args[0];
    }
  };
}

export function createObj(fields: Iterable<[string, any]>) {
  const obj: any = {};
  for (const kv of fields) {
    obj[kv[0]] = kv[1];
  }
  return obj;
}

export function jsOptions<T>(mutator: (x: T) => void): T {
  const opts = {} as T;
  mutator(opts);
  return opts;
}

export function jsSpread<T>(source: T, mutator: (x: T) => void): T {
  const copy = { ...source };
  mutator(copy);
  return copy;
}

export function round(value: number, digits: number = 0) {
  return roundToMode(value, digits, MidpointRounding.ToEven);
}

export function roundFloat32(value: number, digits: number = 0) {
  return roundToModeFloat32(value, digits, MidpointRounding.ToEven);
}

export const MidpointRounding = {
  ToEven: 0,
  AwayFromZero: 1,
  ToZero: 2,
  ToNegativeInfinity: 3,
  ToPositiveInfinity: 4,
} as const;

function invalidMidpointRounding(mode: number) {
  return new Exception(`The value '${mode}' is not valid for this usage of the type MidpointRounding. (Parameter 'mode')`);
}

function roundToModeWithLimits(value: number, digits: number, mode: number, maxDigits: number, limit: number): number {
  if (!(digits >= 0 && digits <= maxDigits)) {
    throw new Exception(`Rounding digits must be between 0 and ${maxDigits}, inclusive. (Parameter 'digits')`);
  }
  // .NET returns values at or above the limit unchanged, without validating mode
  if (!(Math.abs(value) < limit)) {
    return value;
  }
  const m = Math.pow(10, digits);
  let v = value * m;
  switch (mode) {
    case MidpointRounding.ToEven: {
      const r = Math.round(v);
      v = r - v === 0.5 && r % 2 !== 0 ? r - 1 : r;
      break;
    }
    case MidpointRounding.AwayFromZero: {
      const i = Math.trunc(v);
      const f = v - i;
      v = Math.abs(f) >= 0.5 ? i + Math.sign(f) : i;
      break;
    }
    case MidpointRounding.ToZero: v = Math.trunc(v); break;
    case MidpointRounding.ToNegativeInfinity: v = Math.floor(v); break;
    case MidpointRounding.ToPositiveInfinity: v = Math.ceil(v); break;
    default: throw invalidMidpointRounding(mode);
  }
  return v / m;
}

export function roundMode(value: number, mode: number): number {
  if (!(mode >= MidpointRounding.ToEven && mode <= MidpointRounding.ToPositiveInfinity)) {
    throw invalidMidpointRounding(mode);
  }
  return roundToModeWithLimits(value, 0, mode, 15, 1e16);
}

export function roundToMode(value: number, digits: number, mode: number): number {
  return roundToModeWithLimits(value, digits, mode, 15, 1e16);
}

export function roundToModeFloat32(value: number, digits: number, mode: number): number {
  return roundToModeWithLimits(value, digits, mode, 6, 1e8);
}

// Math.Round with a MidpointRounding: ToEven 0, AwayFromZero 1, ToZero 2, ToNegativeInfinity 3, ToPositiveInfinity 4
export function roundWith(value: number, digits: number, mode: number) {
  if (mode === 0) { return round(value, digits); }
  // As .NET: scale, round the exact product, scale back
  const m = Math.pow(10, digits);
  const n = value * m;
  let r: number;
  if (mode === 1) {
    const a = Math.abs(n);
    const i = Math.floor(a);
    r = Math.sign(n) * (a - i >= 0.5 ? i + 1 : i);
  } else {
    r = mode === 2 ? Math.trunc(n) : mode === 3 ? Math.floor(n) : Math.ceil(n);
  }
  return r / m;
}

export function sign(x: number): number {
  if (Number.isNaN(x)) {
    throw new Exception("Function does not accept floating point Not-a-Number values.");
  }
  return x > 0 ? 1 : x < 0 ? -1 : 0;
}

export function unescapeDataString(s: string): string {
  // https://stackoverflow.com/a/4458580/524236
  return decodeURIComponent((s).replace(/\+/g, "%20"));
}
export function escapeDataString(s: string): string {
  return encodeURIComponent(s).replace(/!/g, "%21")
    .replace(/'/g, "%27")
    .replace(/\(/g, "%28")
    .replace(/\)/g, "%29")
    .replace(/\*/g, "%2A");
}
export function escapeUriString(s: string): string {
  return encodeURI(s);
}

// ICollection.Clear and Count members can be called on Arrays
// or Dictionaries so we need a runtime check (see #1120)
export function count<T>(col: Iterable<T>): number {
  if (isArrayLike(col)) {
    return col.length;
  } else {
    let count = 0;
    for (const _ of col) {
      count++;
    }
    return count;
  }
}

export function clear<T>(col: Iterable<T>): void {
  if (Array.isArray(col)) {
    col.length = 0;
  } else if (ArrayBuffer.isView(col)) {
    // TODO: throw for typed arrays?
  } else if (typeof (col as any).clear === "function") {
    (col as any).clear(); // map, set
  } else if (typeof (col as any)["System.Collections.Generic.ICollection`1.Clear"] === "function") {
    (col as any)["System.Collections.Generic.ICollection`1.Clear"](); // collection
  } else if (typeof (col as any)["System.Collections.IList.Clear"] === "function") {
    (col as any)["System.Collections.IList.Clear"](); // collection
  } else {
    // TODO: throw for other collections?
  }
}

// The original curried function rides on its adapter so curryN can hand it back
const curriedKey = Symbol("curried");
type CurriedAdapter = { [curriedKey]?: object };

function getCurried(f: object | null | undefined): object | undefined {
  return f == null ? undefined : (f as CurriedAdapter)[curriedKey];
}

export function uncurry2<T1, T2, TResult>(f: (a1: T1) => (a2: T2) => TResult) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2) => TResult }
  const f2 = (a1: T1, a2: T2) => f(a1)(a2);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry2<T1, T2, TResult>(f: (a1: T1, a2: T2) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as ((a1: T1) => (a2: T2) => TResult) ?? ((a1: T1) => (a2: T2) => f(a1, a2));
}

export function uncurry3<T1, T2, T3, TResult>(f: (a1: T1) => (a2: T2) => (a3: T3) => TResult) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3) => f(a1)(a2)(a3);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry3<T1, T2, T3, TResult>(f: (a1: T1, a2: T2, a3: T3) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => f(a1, a2, a3));
}

export function uncurry4<T1, T2, T3, T4, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4) => f(a1)(a2)(a3)(a4);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry4<T1, T2, T3, T4, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => f(a1, a2, a3, a4));
}

export function uncurry5<T1, T2, T3, T4, T5, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5) => f(a1)(a2)(a3)(a4)(a5);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry5<T1, T2, T3, T4, T5, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => f(a1, a2, a3, a4, a5));
}

export function uncurry6<T1, T2, T3, T4, T5, T6, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6) => f(a1)(a2)(a3)(a4)(a5)(a6);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry6<T1, T2, T3, T4, T5, T6, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => f(a1, a2, a3, a4, a5, a6));
}

export function uncurry7<T1, T2, T3, T4, T5, T6, T7, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry7<T1, T2, T3, T4, T5, T6, T7, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => f(a1, a2, a3, a4, a5, a6, a7));
}

export function uncurry8<T1, T2, T3, T4, T5, T6, T7, T8, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry8<T1, T2, T3, T4, T5, T6, T7, T8, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => f(a1, a2, a3, a4, a5, a6, a7, a8));
}

export function uncurry9<T1, T2, T3, T4, T5, T6, T7, T8, T9, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry9<T1, T2, T3, T4, T5, T6, T7, T8, T9, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9));
}

export function uncurry10<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9)(a10);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry10<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9, a10));
}

export function uncurry11<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9)(a10)(a11);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry11<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9, a10, a11));
}

export function uncurry12<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9)(a10)(a11)(a12);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry12<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9, a10, a11, a12));
}

export function uncurry13<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9)(a10)(a11)(a12)(a13);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry13<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9, a10, a11, a12, a13));
}

export function uncurry14<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9)(a10)(a11)(a12)(a13)(a14);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry14<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9, a10, a11, a12, a13, a14));
}

export function uncurry15<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9)(a10)(a11)(a12)(a13)(a14)(a15);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry15<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9, a10, a11, a12, a13, a14, a15));
}

export function uncurry16<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9)(a10)(a11)(a12)(a13)(a14)(a15)(a16);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry16<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9, a10, a11, a12, a13, a14, a15, a16));
}

export function uncurry17<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16, T17, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9)(a10)(a11)(a12)(a13)(a14)(a15)(a16)(a17);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry17<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16, T17, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9, a10, a11, a12, a13, a14, a15, a16, a17));
}

export function uncurry18<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16, T17, T18, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => (a18: T18) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17, a18: T18) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17, a18: T18) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9)(a10)(a11)(a12)(a13)(a14)(a15)(a16)(a17)(a18);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry18<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16, T17, T18, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17, a18: T18) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => (a18: T18) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => (a18: T18) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9, a10, a11, a12, a13, a14, a15, a16, a17, a18));
}

export function uncurry19<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16, T17, T18, T19, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => (a18: T18) => (a19: T19) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17, a18: T18, a19: T19) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17, a18: T18, a19: T19) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9)(a10)(a11)(a12)(a13)(a14)(a15)(a16)(a17)(a18)(a19);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry19<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16, T17, T18, T19, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17, a18: T18, a19: T19) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => (a18: T18) => (a19: T19) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => (a18: T18) => (a19: T19) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9, a10, a11, a12, a13, a14, a15, a16, a17, a18, a19));
}

export function uncurry20<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16, T17, T18, T19, T20, TResult>(
  f: (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => (a18: T18) => (a19: T19) => (a20: T20) => TResult
) {
  if (f == null) { return null as unknown as (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17, a18: T18, a19: T19, a20: T20) => TResult }
  const f2 = (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17, a18: T18, a19: T19, a20: T20) => f(a1)(a2)(a3)(a4)(a5)(a6)(a7)(a8)(a9)(a10)(a11)(a12)(a13)(a14)(a15)(a16)(a17)(a18)(a19)(a20);
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curry20<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16, T17, T18, T19, T20, TResult>(f: (a1: T1, a2: T2, a3: T3, a4: T4, a5: T5, a6: T6, a7: T7, a8: T8, a9: T9, a10: T10, a11: T11, a12: T12, a13: T13, a14: T14, a15: T15, a16: T16, a17: T17, a18: T18, a19: T19, a20: T20) => TResult) {
  if (f == null) { return null as never; }
  return getCurried(f) as (a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => (a18: T18) => (a19: T19) => (a20: T20) => TResult
    ?? ((a1: T1) => (a2: T2) => (a3: T3) => (a4: T4) => (a5: T5) => (a6: T6) => (a7: T7) => (a8: T8) => (a9: T9) => (a10: T10) => (a11: T11) => (a12: T12) => (a13: T13) => (a14: T14) => (a15: T15) => (a16: T16) => (a17: T17) => (a18: T18) => (a19: T19) => (a20: T20) => f(a1, a2, a3, a4, a5, a6, a7, a8, a9, a10, a11, a12, a13, a14, a15, a16, a17, a18, a19, a20));
}

// Arities above the fixed helpers (the compiler emits these from 21 arguments up). Same contract as
// uncurry2..20/curry2..20: null passes through, exactly `arity` arguments are forwarded, and the adapter
// remembers the curried function it wraps so currying it again hands the original back.
export function uncurryN(arity: number, f: Function | null | undefined): any {
  if (f == null) { return null; }
  const f2 = (...args: unknown[]) => {
    let res: any = f;
    for (let i = 0; i < arity; i++) {
      res = res(args[i]);
    }
    return res;
  };
  (f2 as CurriedAdapter)[curriedKey] = f;
  return f2;
}

export function curryN(arity: number, f: Function | null | undefined): any {
  if (f == null) { return null; }
  const curryFrom = (args: unknown[]) => (arg: unknown): unknown =>
    args.length + 1 >= arity ? f(...args, arg) : curryFrom([...args, arg]);
  return getCurried(f) ?? curryFrom([]);
}

// More performant method to copy arrays, see #2352
// The `Failure` active pattern: in .NET it matches only an exception whose type is System.Exception. A JS error
// that is not a Fable exception (TypeError, SyntaxError, ...) has no .NET type and still matches.
export function failurePattern(e: any): string | undefined {
  return (e instanceof Exception && e.constructor !== Exception) || e instanceof ErrorException ? undefined : e?.message;
}

// Fields named `constructor` or `__proto__` are stored with a trailing `$` (see sanitizeMemberName in Fable2Babel)
export function fieldKey(name: string): string {
  return name === "constructor" || name === "__proto__" ? name + "$" : name;
}

// The F# name of a stored field, for printing and serialisation
export function fieldName(key: string): string {
  return key === "constructor$" || key === "__proto__$" ? key.slice(0, -1) : key;
}

// Double.ToString() and Single.ToString(): the shortest digits that round-trip, as JS gives them, written as .NET
// writes them: fixed for decimal exponents from -4 to 16 (8 for Single), otherwise like 1.5E+20 and 1E-05; -0 is
// kept. `exponential` is the value's digits as from toExponential().
function formatShortest(x: number, exponential: string, maxExponent: number): string {
  const e = exponential.indexOf("e");
  const exponent = parseInt(exponential.slice(e + 1), 10);
  const sign = x < 0 ? "-" : "";
  const mantissa = exponential.slice(x < 0 ? 1 : 0, e);
  if (exponent > -5 && exponent < maxExponent) {
    const digits = mantissa.replace(".", "");
    if (exponent >= 0) {
      const integral = digits.slice(0, exponent + 1).padEnd(exponent + 1, "0");
      const fraction = digits.slice(exponent + 1);
      return sign + integral + (fraction.length > 0 ? "." + fraction : "");
    }
    return sign + "0." + "0".repeat(-exponent - 1) + digits;
  }
  return sign + mantissa + "E" + (exponent < 0 ? "-" : "+") + String(Math.abs(exponent)).padStart(2, "0");
}

export function doubleToString(x: number): string {
  if (x === 0) { return Object.is(x, -0) ? "-0" : "0"; }
  if (!isFinite(x)) { return x.toString(); }
  return formatShortest(x, x.toExponential(), 17);
}

export function singleToString(x: number): string {
  x = Math.fround(x);
  if (x === 0) { return Object.is(x, -0) ? "-0" : "0"; }
  if (!isFinite(x)) { return x.toString(); }
  // The fewest digits that read back as the same Single
  let exponential = x.toExponential(8);
  for (let digits = 0; digits < 8; digits++) {
    const candidate = x.toExponential(digits);
    if (Math.fround(parseFloat(candidate)) === x) {
      exponential = candidate;
      break;
    }
  }
  return formatShortest(x, exponential.replace(/\.?0+e/, "e"), 9);
}

export function copyToArray<T>(source: MutableArray<T>, sourceIndex: number, target: MutableArray<T>, targetIndex: number, count: number): void {
  if (ArrayBuffer.isView(source) && ArrayBuffer.isView(target)) {
    (target as any).set((source as any).subarray(sourceIndex, sourceIndex + count), targetIndex);
  } else if (source === target && targetIndex > sourceIndex) {
    // Overlapping ranges of one array: copy from the end, as Array.Copy preserves the source
    for (let i = count - 1; i >= 0; --i) {
      target[targetIndex + i] = source[sourceIndex + i]!;
    }
  } else {
    for (let i = 0; i < count; ++i) {
      target[targetIndex + i] = source[sourceIndex + i]!;
    }
  }
}
