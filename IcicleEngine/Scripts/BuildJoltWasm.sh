#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
JOLT_NATIVE_DIR="$ROOT/Native/Jolt"
OUT_WASM="${OUT_WASM:-$ROOT/Native/Wasm/icicle-jolt.wasm}"

JOLT_TAG="v5.7.0"
JOLT_COMMIT="cf16769bb0ede9c45d57d06068ff0689e9702f5c"
JOLT_URL="https://github.com/jrouwe/JoltPhysics.git"

# Reuse cached pinned Jolt source from this tree or, in a git worktree, from the common repo checkout.
resolve_src_cache() {
  if [[ -n "${ICICLE_JOLT_SRC_CACHE:-}" ]]; then
    echo "$ICICLE_JOLT_SRC_CACHE"
    return
  fi
  local local_cache="$ROOT/.icicle/scratch/build-wasm"
  if [[ -d "$local_cache/jolt/.git" ]]; then
    echo "$local_cache"
    return
  fi
  local common_git
  if common_git="$(git -C "$ROOT" rev-parse --git-common-dir 2>/dev/null)"; then
    local shared_cache
    shared_cache="$(cd "$ROOT" && cd "$common_git/.." && pwd)/IcicleEngine/.icicle/scratch/build-wasm"
    if [[ -d "$shared_cache/jolt/.git" ]]; then
      echo "$shared_cache"
      return
    fi
  fi
  echo "$local_cache"
}

ensure_pinned_repo() {
  local dir="$1" url="$2" tag="$3" expected="$4"
  if [[ ! -d "$dir/.git" ]]; then
    mkdir -p "$(dirname "$dir")"
    git clone -q --depth 1 --branch "$tag" "$url" "$dir"
  fi
  local actual
  actual="$(git -C "$dir" rev-parse HEAD)"
  if [[ "$actual" != "$expected" ]]; then
    echo "error: $dir is at '$actual', expected pinned commit '$expected'" >&2
    exit 1
  fi
}

setup_emscripten() {
  if [[ -n "${EMCC:-}" ]]; then
    EMXX="${EMXX:-${EMCC%emcc}em++}"
  else
    local dotnet_root="${DOTNET_ROOT:-$HOME/.dotnet}"
    local sdk_dir
    sdk_dir="$(ls -d "$dotnet_root"/packs/Microsoft.NET.Runtime.Emscripten.*.Sdk.*/*/tools 2>/dev/null | sort -V | tail -n 1 || true)"
    if [[ -n "$sdk_dir" && -x "$sdk_dir/emscripten/em++" ]]; then
      local pack_ver
      pack_ver="$(basename "$(dirname "$(dirname "$sdk_dir")")")"
      pack_ver="${pack_ver#Microsoft.NET.Runtime.Emscripten.}"
      pack_ver="${pack_ver%%.Sdk.*}"
      local node_bin cache_dir
      node_bin="$(ls "$dotnet_root"/packs/Microsoft.NET.Runtime.Emscripten."$pack_ver".Node.*/*/tools/bin/node 2>/dev/null | sort -V | tail -n 1 || true)"
      cache_dir="$(ls -d "$dotnet_root"/packs/Microsoft.NET.Runtime.Emscripten."$pack_ver".Cache.*/*/tools/emscripten/cache 2>/dev/null | sort -V | tail -n 1 || true)"
      export DOTNET_EMSCRIPTEN_LLVM_ROOT="${DOTNET_EMSCRIPTEN_LLVM_ROOT:-$sdk_dir/bin}"
      export DOTNET_EMSCRIPTEN_BINARYEN_ROOT="${DOTNET_EMSCRIPTEN_BINARYEN_ROOT:-$sdk_dir}"
      if [[ -n "$node_bin" ]]; then
        export DOTNET_EMSCRIPTEN_NODE_JS="${DOTNET_EMSCRIPTEN_NODE_JS:-$node_bin}"
      fi
      if [[ -n "$cache_dir" && -z "${EM_CACHE:-}" ]]; then
        export EM_CACHE="$cache_dir"
        export FROZEN_CACHE="${FROZEN_CACHE:-1}"
      fi
      EMCC="$sdk_dir/emscripten/emcc"
      EMXX="$sdk_dir/emscripten/em++"
      WASM_OPT="${WASM_OPT:-$sdk_dir/bin/wasm-opt}"
    elif command -v em++ >/dev/null 2>&1; then
      EMXX="$(command -v em++)"
      EMCC="${EMXX%em++}emcc"
    else
      echo "error: em++ not found (install .NET wasm-tools workload or set EMCC)" >&2
      exit 1
    fi
  fi
  if [[ -z "${WASM_OPT:-}" ]] && command -v wasm-opt >/dev/null 2>&1; then
    WASM_OPT="$(command -v wasm-opt)"
  fi
}

SRC_CACHE="$(resolve_src_cache)"
JOLT_DIR="$SRC_CACHE/jolt"
ensure_pinned_repo "$JOLT_DIR" "$JOLT_URL" "$JOLT_TAG" "$JOLT_COMMIT"
setup_emscripten

BUILD_DIR="$ROOT/.icicle/scratch/build-wasm/jolt-obj"
rm -rf "$BUILD_DIR"
mkdir -p "$BUILD_DIR" "$(dirname "$OUT_WASM")"

CXXFLAGS=(
  -std=c++17
  -Oz
  -DNDEBUG
  -msimd128
  -msse4.2
  -ffp-contract=off
  -DJPH_CROSS_PLATFORM_DETERMINISTIC
  -DJPH_OBJECT_LAYER_BITS=16
  -fno-exceptions
  -fno-rtti
  -fvisibility=hidden
  -fvisibility-inlines-hidden
  -ffunction-sections
  -fdata-sections
  -I"$JOLT_DIR"
)

# Minimal Jolt source set matching the shapes, joints, queries, and CharacterVirtual in IcicleJolt.cpp.
JOLT_SOURCES=(
  Core/Color.cpp
  Core/Factory.cpp
  Core/IssueReporting.cpp
  Core/JobSystemSingleThreaded.cpp
  Core/Memory.cpp
  Core/RTTI.cpp
  Core/StringTools.cpp
  Core/TickCounter.cpp
  Geometry/ConvexHullBuilder.cpp
  Geometry/ConvexHullBuilder2D.cpp
  Geometry/OrientedBox.cpp
  Math/Vec3.cpp
  ObjectStream/SerializableObject.cpp
  Physics/Body/Body.cpp
  Physics/Body/BodyCreationSettings.cpp
  Physics/Body/BodyInterface.cpp
  Physics/Body/BodyManager.cpp
  Physics/Body/MassProperties.cpp
  Physics/Body/MotionProperties.cpp
  Physics/Character/CharacterBase.cpp
  Physics/Character/CharacterVirtual.cpp
  Physics/Collision/BroadPhase/BroadPhase.cpp
  Physics/Collision/BroadPhase/BroadPhaseQuadTree.cpp
  Physics/Collision/BroadPhase/QuadTree.cpp
  Physics/Collision/CastConvexVsTriangles.cpp
  Physics/Collision/CastSphereVsTriangles.cpp
  Physics/Collision/CollideConvexVsTriangles.cpp
  Physics/Collision/CollideSphereVsTriangles.cpp
  Physics/Collision/CollisionDispatch.cpp
  Physics/Collision/CollisionGroup.cpp
  Physics/Collision/GroupFilter.cpp
  Physics/Collision/ManifoldBetweenTwoFaces.cpp
  Physics/Collision/NarrowPhaseQuery.cpp
  Physics/Collision/PhysicsMaterial.cpp
  Physics/Collision/PhysicsMaterialSimple.cpp
  Physics/Collision/Shape/BoxShape.cpp
  Physics/Collision/Shape/CapsuleShape.cpp
  Physics/Collision/Shape/ConvexHullShape.cpp
  Physics/Collision/Shape/ConvexShape.cpp
  Physics/Collision/Shape/CylinderShape.cpp
  Physics/Collision/Shape/DecoratedShape.cpp
  Physics/Collision/Shape/EmptyShape.cpp
  Physics/Collision/Shape/HeightFieldShape.cpp
  Physics/Collision/Shape/RotatedTranslatedShape.cpp
  Physics/Collision/Shape/Shape.cpp
  Physics/Collision/Shape/SphereShape.cpp
  Physics/Collision/TransformedShape.cpp
  Physics/Constraints/Constraint.cpp
  Physics/Constraints/ConstraintManager.cpp
  Physics/Constraints/ContactConstraintManager.cpp
  Physics/Constraints/DistanceConstraint.cpp
  Physics/Constraints/FixedConstraint.cpp
  Physics/Constraints/HingeConstraint.cpp
  Physics/Constraints/MotorSettings.cpp
  Physics/Constraints/PointConstraint.cpp
  Physics/Constraints/SliderConstraint.cpp
  Physics/Constraints/SpringSettings.cpp
  Physics/Constraints/SwingTwistConstraint.cpp
  Physics/Constraints/TwoBodyConstraint.cpp
  Physics/IslandBuilder.cpp
  Physics/LargeIslandSplitter.cpp
  Physics/PhysicsSystem.cpp
  Physics/PhysicsUpdateContext.cpp
  Physics/SoftBody/SoftBodyMotionProperties.cpp
  Physics/SoftBody/SoftBodyShape.cpp
  Physics/SoftBody/SoftBodySharedSettings.cpp
  Physics/StateRecorderImpl.cpp
)

JOBS="${JOBS:-$(nproc 2>/dev/null || echo 4)}"
OBJS=()
PIDS=()

wait_slot() {
  while (( ${#PIDS[@]} >= JOBS )); do
    wait "${PIDS[0]}"
    PIDS=("${PIDS[@]:1}")
  done
}

compile_cxx() {
  local src="$1" obj="$2"
  OBJS+=("$obj")
  wait_slot
  "$EMXX" "${CXXFLAGS[@]}" -c "$src" -o "$obj" &
  PIDS+=($!)
}

for rel in "${JOLT_SOURCES[@]}"; do
  safe_name="${rel//\//_}"
  compile_cxx "$JOLT_DIR/Jolt/$rel" "$BUILD_DIR/${safe_name%.cpp}.o"
done
compile_cxx "$JOLT_NATIVE_DIR/IcicleJolt.cpp" "$BUILD_DIR/IcicleJolt.o"

for pid in "${PIDS[@]}"; do
  wait "$pid"
done

EXPORTS=(
  _ij_alloc
  _ij_free
  _ij_version
  _ij_world_create
  _ij_world_destroy
  _ij_world_set_gravity
  _ij_body_create
  _ij_body_destroy
  _ij_body_set_pose
  _ij_body_set_velocity
  _ij_body_move_kinematic
  _ij_body_add_force
  _ij_body_add_impulse
  _ij_body_set_dynamic_props
  _ij_body_get_info
  _ij_joint_create
  _ij_joint_update_motor
  _ij_joint_destroy
  _ij_character_create
  _ij_character_destroy
  _ij_character_prepare
  _ij_world_step
  _ij_world_capture
  _ij_world_go_back
  _ij_world_drop_image
  _ij_world_copy_active_states
  _ij_world_copy_all_states
  _ij_world_copy_character_results
  _ij_world_get_event_counts
  _ij_world_drain_events
  _ij_world_get_stats
  _ij_query_raycast
  _ij_query_shape_cast
  _ij_query_overlap_shape
  _ij_query_overlap_point
  _ij_query_raycast_batch
  _ij_query_shape_cast_batch
  _ij_query_overlap_shape_batch
)
EXPORT_LIST="$(IFS=,; echo "${EXPORTS[*]}")"

TMP_WASM="$BUILD_DIR/icicle-jolt.raw.wasm"
"$EMXX" -Oz -fno-exceptions -fno-rtti \
  -Wl,--gc-sections \
  -sSTANDALONE_WASM=1 \
  --no-entry \
  -sALLOW_MEMORY_GROWTH=1 \
  -sINITIAL_MEMORY=8388608 \
  -sSTACK_SIZE=524288 \
  -sERROR_ON_UNDEFINED_SYMBOLS=1 \
  -sEXPORTED_FUNCTIONS="$EXPORT_LIST" \
  "${OBJS[@]}" \
  -o "$TMP_WASM"

OPT_WASM="$BUILD_DIR/icicle-jolt.opt.wasm"
if [[ -n "${WASM_OPT:-}" && -x "$WASM_OPT" ]]; then
  "$WASM_OPT" -Oz --strip-debug --strip-producers \
    --enable-simd \
    --enable-mutable-globals \
    --enable-nontrapping-float-to-int \
    --enable-bulk-memory \
    --enable-bulk-memory-opt \
    --enable-sign-ext \
    --enable-multivalue \
    "$TMP_WASM" -o "$OPT_WASM"
  mv -f "$OPT_WASM" "$OUT_WASM"
else
  mv -f "$TMP_WASM" "$OUT_WASM"
fi

chmod 644 "$OUT_WASM"
rm -rf "$BUILD_DIR"
echo "Built $OUT_WASM ($(wc -c < "$OUT_WASM") bytes)"
