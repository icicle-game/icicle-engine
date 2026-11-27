export type BenchMode =
  | "dynamic"
  | "static"
  | "hierarchy"
  | "hetero-dynamic"
  | "hetero-static"
  | "hetero-hierarchy";
export type EngineId = "icicle" | "three" | "babylon-lite";

export interface EngineRunner {
  readonly engineName: EngineId;
  readonly device: GPUDevice | null;
  readonly pipelineNote: string;
  init(canvas: HTMLCanvasElement, mode: BenchMode, count: number): Promise<void>;
  step(dt: number, elapsed: number): void;
  dispose(): Promise<void> | void;
}
