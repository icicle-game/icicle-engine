import type { Entity, Optional } from "@icicle-engine/core";
import { ColliderFlags, type CollisionEnded, type CollisionStarted } from "@icicle-engine/physics";
import type Jolt from "jolt-physics/wasm";

type JoltModule = typeof Jolt;

/** What the official builds have that their types leave out. */
type JoltExtras = {
  _webidl_malloc(bytes: number): number;
  _webidl_free(pointer: number): void;
  configureWorkerScripts?(url: string, params: unknown): void;
};

/** Where the collector finds its listeners and writes its records, as Wasm heap addresses. */
interface CollectorParams {
  readonly contacts: number;
  readonly activation: number;
  /** A u32 count of records, then `capacity` records of `RECORD` words. */
  readonly records: number;
  readonly capacity: number;
  /** One byte per body index: the Collider's `ColliderFlags`, nonzero when its contacts are reported. */
  readonly reports: number;
  /** A u32 count of the threads, the App Thread among them, that have installed the collector. */
  readonly started: number;
}

/** Two bodies in contact whose collision is reported, `a` < `b`. */
interface Touch {
  readonly a: Entity;
  readonly b: Entity;
  readonly flags: number;
  /** Handles of a and b. */
  readonly handles: readonly [number, number];
  /** Contacts between their sub-shapes. */
  contacts: number;
}

/** Sorted collision events and deactivated body handles drained from one Physics Step. */
export interface ContactDrain {
  readonly started: CollisionStarted[];
  readonly ended: CollisionEnded[];
  /** Handles of bodies that fell asleep during the Physics Step. */
  readonly asleep: number[];
}

/** Current contact and worker counters owned by a ContactChannel. */
export interface ContactChannelStats {
  /** Pairs of bodies in contact whose collisions are reported. */
  readonly contacts: number;
  /** Contact and activation records dropped because a Physics Step exceeded the channel capacity. */
  readonly droppedEvents: number;
  /** Jolt worker threads that have loaded the collector, besides the App Thread. */
  readonly workerThreads: number;
}

/** Shared-memory channel carrying Jolt contact and body-activation events to the App Thread. */
export interface ContactChannel {
  /** Attaches the channel's contact and activation listeners to the Jolt PhysicsSystem. */
  install(physicsSystem: Jolt.PhysicsSystem): void;
  /** Records a body's reporting flags; nonzero sensor/events bits enable contact reporting. */
  setReported(handle: number, flags: number): void;
  /** Clears reporting for a removed body and queues ends for all of its active contacts. */
  removeBody(handle: number): void;
  /** Atomically drains step records into sorted collision events and deactivated body handles. */
  drain(entityOf: (handle: number) => Optional<Entity>): ContactDrain;
  /** Current contact count, cumulative dropped records, and started Jolt worker threads. */
  stats(): ContactChannelStats;
  /** Destroys the Jolt listeners and frees the Wasm heap buffers. */
  dispose(): void;
}

/** How many contact and activation records one Physics Step keeps by default; more are dropped and counted. */
const DEFAULT_CAPACITY = 16384;
/** Words per record: kind, the two handles, a contact point and a normal from the first body to the second. */
const RECORD = 9;
// Record kinds; the collector writes them as literals, since it cannot see this module.
const ADDED = 1;
const REMOVED = 2;
const DEACTIVATED = 3;
/** The bits of a Jolt BodyID that are its index. */
const INDEX = 0x7fffff;

/**
 * Gives the contact and activation listeners their callbacks on the calling thread. Jolt calls them
 * on whichever thread runs that part of the Physics Step, so in the multithread build this runs
 * once on every Jolt thread too, from its source text: it must use nothing but its arguments.
 * Records go to the Wasm heap, which every thread shares; a slot is taken atomically, and records
 * past the capacity are counted but dropped.
 */
function installCollector(J: JoltModule, p: CollectorParams): void {
  const count = p.records >> 2;
  const record = (kind: number, a: number, b: number, manifold?: Jolt.ContactManifold) => {
    const slot = Atomics.add(J.HEAPU32, count, 1);
    if (slot >= p.capacity) return;
    const at = count + 1 + slot * 9;
    J.HEAPU32[at] = kind;
    J.HEAPU32[at + 1] = a;
    J.HEAPU32[at + 2] = b;
    if (!manifold) return;
    const point = manifold.GetWorldSpaceContactPointOn1(0);
    const normal = manifold.mWorldSpaceNormal;
    J.HEAPF32[at + 3] = point.GetX();
    J.HEAPF32[at + 4] = point.GetY();
    J.HEAPF32[at + 5] = point.GetZ();
    J.HEAPF32[at + 6] = normal.GetX();
    J.HEAPF32[at + 7] = normal.GetY();
    J.HEAPF32[at + 8] = normal.GetZ();
  };
  const reported = (a: number, b: number) =>
    J.HEAPU8[p.reports + (a & 0x7fffff)] !== 0 || J.HEAPU8[p.reports + (b & 0x7fffff)] !== 0;
  // Handles are read from the Wasm heap: each thread keeps every wrapper it made, by address, forever.
  let idAt = -1;
  const handleOf = (body: number) => {
    if (idAt < 0) idAt = J.getPointer(J.wrapPointer(body, J.Body).GetID()) - body;
    return J.HEAPU32[(body + idAt) >> 2] as number;
  };

  const contacts = J.wrapPointer(p.contacts, J.ContactListenerJS);
  contacts.OnContactValidate = () => J.ValidateResult_AcceptAllContactsForThisBodyPair;
  contacts.OnContactAdded = (body1, body2, manifold) => {
    const a = handleOf(body1);
    const b = handleOf(body2);
    if (reported(a, b)) record(1, a, b, J.wrapPointer(manifold, J.ContactManifold));
  };
  contacts.OnContactPersisted = () => {};
  contacts.OnContactRemoved = (pair) => {
    // Each BodyID is followed by a SubShapeID, all of one word.
    const a = J.HEAPU32[pair >> 2] as number;
    const b = J.HEAPU32[(pair >> 2) + 2] as number;
    if (reported(a, b)) record(2, a, b);
  };
  const activation = J.wrapPointer(p.activation, J.BodyActivationListenerJS);
  activation.OnBodyActivated = () => {};
  activation.OnBodyDeactivated = (id) => record(3, J.HEAPU32[id >> 2] as number, 0);
  Atomics.add(J.HEAPU32, p.started >> 2, 1);
}

/** A module that installs the collector on a Jolt thread, as `configureWorkerScripts` expects. */
const collectorScript: string = `data:text/javascript,${encodeURIComponent(
  `export default async function (J, p) { (${installCollector})(J, p); }`,
)}`;

const byPair = (x: { a: Entity; b: Entity }, y: { a: Entity; b: Entity }): number =>
  x.a - y.a || x.b - y.b;

/**
 * Allocates the shared Wasm ring buffer and Jolt contact/activation listeners, installs the
 * collector on the calling thread, and registers the worker script for multithread builds.
 * Call before creating `JoltInterface` so Jolt threads load the collector as they start, then
 * call `install(physicsSystem)` once the `PhysicsSystem` exists.
 */
export function createContactChannel(
  J: JoltModule,
  maxBodies: number,
  capacity: number = DEFAULT_CAPACITY,
): ContactChannel {
  const extras = J as JoltModule & JoltExtras;
  const contacts = new J.ContactListenerJS();
  const activation = new J.BodyActivationListenerJS();
  const records = extras._webidl_malloc(4 + capacity * RECORD * 4);
  const reports = extras._webidl_malloc(maxBodies);
  const started = extras._webidl_malloc(4);
  J.HEAPU32[records >> 2] = 0;
  J.HEAPU32[started >> 2] = 0;
  J.HEAPU8.fill(0, reports, reports + maxBodies);

  const params: CollectorParams = {
    contacts: J.getPointer(contacts),
    activation: J.getPointer(activation),
    records,
    capacity,
    reports,
    started,
  };
  installCollector(J, params);
  extras.configureWorkerScripts?.(collectorScript, params);

  /** By the two handles, lower first. */
  const touching = new Map<string, Touch>();
  /** Pairs whose body was removed; they end at the next drain. */
  const ended: Touch[] = [];
  /** Records dropped because a Physics Step had more than the buffer holds. */
  let dropped = 0;
  let disposed = false;

  return {
    install(physicsSystem) {
      physicsSystem.SetContactListener(contacts);
      physicsSystem.SetBodyActivationListener(activation);
    },

    setReported(handle, flags) {
      J.HEAPU8[reports + (handle & INDEX)] = flags & (ColliderFlags.sensor | ColliderFlags.events);
    },

    removeBody(handle) {
      J.HEAPU8[reports + (handle & INDEX)] = 0;
      // Its collisions end now rather than whenever Jolt reports the contacts gone.
      for (const [key, touch] of touching) {
        if (!touch.handles.includes(handle)) continue;
        touching.delete(key);
        ended.push(touch);
      }
    },

    drain(entityOf) {
      const { HEAPU32, HEAPF32, HEAPU8 } = J;
      const count = Atomics.exchange(HEAPU32, records >> 2, 0);
      dropped += Math.max(0, count - capacity);
      // Net contacts gained by each pair, and where its first new contact is.
      const changes = new Map<string, { h1: number; h2: number; net: number; at: number }>();
      const asleep: number[] = [];
      for (let i = 0; i < Math.min(count, capacity); i++) {
        const at = (records >> 2) + 1 + i * RECORD;
        const [kind, h1, h2] = HEAPU32.subarray(at, at + 3) as unknown as [number, number, number];
        if (kind === DEACTIVATED) {
          asleep.push(h1);
          continue;
        }
        const key = h1 < h2 ? `${h1} ${h2}` : `${h2} ${h1}`;
        const change = changes.get(key) ?? { h1, h2, net: 0, at: -1 };
        changes.set(key, change);
        if (kind === REMOVED) {
          change.net--;
          continue;
        }
        if (kind === ADDED) {
          change.net++;
          if (change.at < 0) Object.assign(change, { h1, h2, at });
        }
      }

      const xyz = (at: number, sign: number): [number, number, number] => [
        sign * (HEAPF32[at] as number),
        sign * (HEAPF32[at + 1] as number),
        sign * (HEAPF32[at + 2] as number),
      ];
      const starts: CollisionStarted[] = [];
      const ends = ended.splice(0);
      for (const [key, { h1, h2, net, at }] of changes) {
        const touch = touching.get(key);
        if (touch) {
          touch.contacts += net;
          if (touch.contacts <= 0) {
            touching.delete(key);
            ends.push(touch);
          }
          continue;
        }
        const e1 = entityOf(h1);
        const e2 = entityOf(h2);
        // Gone bodies' pairs already ended when they were removed.
        if (net <= 0 || e1 === undefined || e2 === undefined) continue;
        const flags =
          ((HEAPU8[reports + (h1 & INDEX)] as number) |
            (HEAPU8[reports + (h2 & INDEX)] as number)) &
          ColliderFlags.sensor;
        const flip = e2 < e1 ? -1 : 1;
        const [a, b] = flip > 0 ? [e1, e2] : [e2, e1];
        touching.set(key, { a, b, flags, handles: [h1, h2], contacts: net });
        starts.push({
          a,
          b,
          // shortcut: with several new sub-shape contacts in one step, which one gives the point
          // depends on thread timing; compound Colliders will need the pick made deterministic.
          point: xyz(at + 3, 1),
          normal: xyz(at + 6, flip),
          flags,
        });
      }
      return {
        started: starts.sort(byPair),
        ended: ends.sort(byPair).map(({ a, b, flags }) => ({ a, b, flags })),
        asleep,
      };
    },

    stats() {
      return {
        contacts: touching.size,
        droppedEvents: dropped,
        // A Jolt thread starts only once it has imported the collector, which a Content Security
        // Policy without data: in script-src forbids; Jolt then does without it.
        workerThreads: Atomics.load(J.HEAPU32, started >> 2) - 1,
      };
    },

    dispose() {
      if (disposed) return;
      disposed = true;
      J.destroy(contacts);
      J.destroy(activation);
      extras._webidl_free(records);
      extras._webidl_free(reports);
      extras._webidl_free(started);
    },
  };
}
