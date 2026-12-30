# Plugins in project.icicle

A table turns an Optional Plugin on, and its keys are the options:

```toml
[plugins."icicle.audio"]

[plugins."icicle.physics.jolt"]
maxBodies = 20000
```

The Editor writes these tables in Project Settings. Written by a test from the engine itself, do not edit.

## Optional Plugins

### icicle.animation



### icicle.audio



### icicle.footIk



### icicle.logic



### icicle.nav



### icicle.particles



| Option | Value | Default | Meaning |
| --- | --- | --- | --- |
| `budget` | whole number, at least 1 |  |  |

### icicle.physics.jolt



| Option | Value | Default | Meaning |
| --- | --- | --- | --- |
| `maxBodies` | whole number, 1 to 8388608 | `10240` |  |
| `maxBodyPairs` | whole number, 1 to 107374182 | `65536` |  |
| `maxContactConstraints` | whole number, 1 to 8521760 | `10240` |  |
| `workerThreads` | `auto` or whole number, at least 0 | `0` |  |
| `velocityIterations` | whole number, at least 1 | `8` |  |
| `substeps` | whole number, at least 1 | `1` |  |
| `interpolate` | true or false | `true` |  |

### icicle.rootMotion



### icicle.stateTree



### icicle.ui



### icicle.vrm.materials



## Plugins that are always on

They take a table only to be given options.

### icicle.app



| Option | Value | Default | Meaning |
| --- | --- | --- | --- |
| `seed` | whole number, at least 0 | `0` |  |
| `fixedStep` | number, at least 0 | `0.016666666666666666` |  |
| `maxFixedSteps` | whole number, at least 0 | `4` |  |

### icicle.assetResidency



| Option | Value | Default | Meaning |
| --- | --- | --- | --- |
| `budgets` | table | `{}` |  |

### icicle.render



| Option | Value | Default | Meaning |
| --- | --- | --- | --- |
| `width` | whole number, at least 1 | `1280` |  |
| `height` | whole number, at least 1 | `720` |  |
