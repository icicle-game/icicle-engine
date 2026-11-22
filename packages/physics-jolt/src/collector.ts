import type Jolt from "jolt-physics/wasm";

type JoltModule = typeof Jolt;

/** Where the collector finds its listeners and writes its records, as Wasm heap addresses. */
export interface CollectorParams {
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

/** Words per record: kind, the two handles, a contact point and a normal from the first body to the second. */
export const RECORD = 9;
// Record kinds; the collector writes them as literals, since it cannot see this module.
export const ADDED = 1;
export const DEACTIVATED = 3;

/**
 * Gives the contact and activation listeners their callbacks on the calling thread. Jolt calls them
 * on whichever thread runs that part of the Physics Step, so in the multithread build this runs
 * once on every Jolt thread too, from its source text: it must use nothing but its arguments.
 * Records go to the Wasm heap, which every thread shares; a slot is taken atomically, and records
 * past the capacity are counted but dropped.
 */
export function installCollector(J: JoltModule, p: CollectorParams): void {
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
  const handleOf = (body: number) =>
    J.wrapPointer(body, J.Body).GetID().GetIndexAndSequenceNumber();

  const contacts = J.wrapPointer(p.contacts, J.ContactListenerJS);
  contacts.OnContactValidate = () => J.ValidateResult_AcceptAllContactsForThisBodyPair;
  contacts.OnContactAdded = (body1, body2, manifold) => {
    const a = handleOf(body1);
    const b = handleOf(body2);
    if (reported(a, b)) record(1, a, b, J.wrapPointer(manifold, J.ContactManifold));
  };
  contacts.OnContactPersisted = () => {};
  contacts.OnContactRemoved = (pair) => {
    const ids = J.wrapPointer(pair, J.SubShapeIDPair);
    const a = ids.GetBody1ID().GetIndexAndSequenceNumber();
    const b = ids.GetBody2ID().GetIndexAndSequenceNumber();
    if (reported(a, b)) record(2, a, b);
  };
  const activation = J.wrapPointer(p.activation, J.BodyActivationListenerJS);
  activation.OnBodyActivated = () => {};
  activation.OnBodyDeactivated = (id) =>
    record(3, J.wrapPointer(id, J.BodyID).GetIndexAndSequenceNumber(), 0);
  Atomics.add(J.HEAPU32, p.started >> 2, 1);
}

/** A module that installs the collector on a Jolt thread, as `configureWorkerScripts` expects. */
export const collectorScript: string = `data:text/javascript,${encodeURIComponent(
  `export default async function (J, p) { (${installCollector})(J, p); }`,
)}`;
