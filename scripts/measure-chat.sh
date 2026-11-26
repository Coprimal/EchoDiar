#!/usr/bin/env bash
#
# measure-chat.sh - Measure a chat question about a meeting on an in-app MLX model with the DEBUG --measure-chat
# harness on this Mac: model load time, time to first token (TTFT) per question, total time, peak phys_footprint and
# the answers (temperature 0). The model stays loaded from the first question to the last, with --kv-reuse on or off.
#
# Usage:
#   scripts/measure-chat.sh [--label L] [--runs 3] [--transcript <transcript.json>] [-- <harness args>]
#       Build Debug, refuse while EchoDiar runs (it is never quit), then run the built binary R times, one after the
#       other: EchoDiar --background --measure-chat <transcript> --out ~/EchoDiarQA/measure/results/<L>-chat-<n>
#       --tag <sha>[-dirty] <harness args>; then the report of these runs.
#   scripts/measure-chat.sh report <result dir>...
#       Per run: load, TTFT and total of Q1 and Q2, peak footprint; then per question the prompt, reused and generated
#       tokens, the generation time (first token until it stopped) and tokens per second, and the prefix snapshot's
#       size (MB, as the peak) and prefill time (--kv-reuse on); the medians per label (runs with an error left out);
#       then the text of the first 64 tokens of each answer (the answer re-encoded with the model's tokenizer by the
#       harness), and whether every run of a label gave the same. Older results without these fields print blanks.
#
#   Defaults: --label run, --runs 3, --transcript ~/EchoDiarQA/measure/results/plan-base15-host-1/transcript.json.
#   <n> is the first free number for <L>-chat. Everything after -- goes to the harness: --questions "q1|q2"
#   (required), --model <MLX catalog id> (mlx-qwen3.5-4b), --kv-reuse on|off (off).
#
set -euo pipefail

MEASURE_DIR="$HOME/EchoDiarQA/measure"
RESULTS="$MEASURE_DIR/results"

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

die() { echo "error: $*" >&2; exit 1; }
usage() { awk 'NR > 2 && /^#/ { sub(/^# ?/, ""); print; next } NR > 2 { exit }' "${BASH_SOURCE[0]}"; }

# ---------------------------------------------------------------------------------------------------------------
# Python (run with /usr/bin/python3 -I: system Python, no site packages, nothing read from the current directory)

# report_py <result dir>...
report_py() {
  /usr/bin/python3 -I - "$@" <<'PY'
import json, os, re, statistics, sys


def num(value, digits=2):
    return "" if value is None else f"{value:.{digits}f}"


def question(result, index):
    questions = result.get("questions") or []
    return questions[index] if index < len(questions) else {}


runs = []
for path in sys.argv[1:]:
    name = os.path.basename(os.path.normpath(path))
    match = re.fullmatch(r"(.+)-chat-(\d+)", name)
    label, number = match.groups() if match else (name, "")
    try:
        with open(os.path.join(path, "result.json"), encoding="utf-8") as f:
            result = json.load(f)
    except (OSError, ValueError):
        result = {"error": "no result.json"}
    runs.append((label, number, result))

print("| label | # | tag | kv reuse | load s | TTFT Q1 s | TTFT Q2 s | total Q1 s | total Q2 s | peak MB | notes |")
print("|---|---|---|---|---|---|---|---|---|---|---|")
for label, number, result in runs:
    q1, q2 = question(result, 0), question(result, 1)
    notes = []
    if result.get("error"):
        notes.append(result["error"])
    if result.get("otherInstances"):
        notes.append(f"{result['otherInstances']} other EchoDiar running")
    for side in ("start", "end"):
        state = (result.get(side) or {}).get("thermalState")
        if state and state != "nominal":
            notes.append(f"thermal {state} at {side}")
    print(f"| {label} | {number} | {result.get('tag') or ''} | {(result.get('options') or {}).get('kvReuse', '')} "
          f"| {num(result.get('loadSeconds'))} | {num(q1.get('ttftSeconds'))} | {num(q2.get('ttftSeconds'))} "
          f"| {num(q1.get('totalSeconds'))} | {num(q2.get('totalSeconds'))} | {num(result.get('maxFootprintMB'), 1)} "
          f"| {'; '.join(notes)} |")

print()
print("| label | # | prompt tok Q1 | reused Q1 | gen tok Q1 | gen s Q1 | tok/s Q1 "
      "| prompt tok Q2 | reused Q2 | gen tok Q2 | gen s Q2 | tok/s Q2 | snapshot MB | snapshot s |")
print("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|")
for label, number, result in runs:
    cells = []
    for index in (0, 1):
        q = question(result, index)
        cells += [str(q.get("promptTokens", "")), str(q.get("reusedTokens", "")), str(q.get("generatedTokens", "")),
                  num(q.get("generationSeconds")), num(q.get("tokensPerSecond"), 1)]
    print(f"| {label} | {number} | {' | '.join(cells)} | {num(result.get('snapshotMB'), 1)} "
          f"| {num(result.get('snapshotSeconds'))} |")

labels = []
for label, _, _ in runs:
    if label not in labels:
        labels.append(label)


def median(values):
    values = [v for v in values if v is not None]
    return statistics.median(values) if values else None


print()
print("Medians (runs without an error):")
print()
print("| label | runs | load s | TTFT Q1 s | TTFT Q2 s | total Q1 s | total Q2 s | peak MB | gen s Q1 | gen s Q2 "
      "| tok/s Q1 | tok/s Q2 | snapshot MB |")
print("|---|---|---|---|---|---|---|---|---|---|---|---|---|")
for label in labels:
    good = [r for l, _, r in runs if l == label and not r.get("error")]
    print(f"| {label} | {len(good)} | {num(median(r.get('loadSeconds') for r in good))} "
          f"| {num(median(question(r, 0).get('ttftSeconds') for r in good))} "
          f"| {num(median(question(r, 1).get('ttftSeconds') for r in good))} "
          f"| {num(median(question(r, 0).get('totalSeconds') for r in good))} "
          f"| {num(median(question(r, 1).get('totalSeconds') for r in good))} "
          f"| {num(median(r.get('maxFootprintMB') for r in good), 1)} "
          f"| {num(median(question(r, 0).get('generationSeconds') for r in good))} "
          f"| {num(median(question(r, 1).get('generationSeconds') for r in good))} "
          f"| {num(median(question(r, 0).get('tokensPerSecond') for r in good), 1)} "
          f"| {num(median(question(r, 1).get('tokensPerSecond') for r in good), 1)} "
          f"| {num(median(r.get('snapshotMB') for r in good), 1)} |")

for label in labels:
    good = [(n, r) for l, n, r in runs if l == label and not r.get("error")]
    if not good:
        continue
    count = max(len(r.get("questions") or []) for _, r in good)
    for index in range(count):
        texts = [(n, question(r, index).get("first64Tokens")) for n, r in good]
        same = len({t for _, t in texts}) == 1
        print()
        print(f"{label} Q{index + 1}, first 64 tokens ({'same in every run' if same else 'DIFFERENT between runs'}):")
        for n, text in (texts[:1] if same else texts):
            print(f"  [{label}-chat-{n}] {json.dumps(text, ensure_ascii=False)}")
PY
}

# ---------------------------------------------------------------------------------------------------------------
# Helpers

LABEL="run"
RUNS=3
TRANSCRIPT="$RESULTS/plan-base15-host-1/transcript.json"
HARNESS_ARGS=()

parse_args() {
  while (($#)); do
    case "$1" in
      --label|--runs|--transcript)
        [[ $# -ge 2 ]] || die "$1 needs a value"
        case "$1" in
          --label) LABEL="$2" ;;
          --runs) RUNS="$2" ;;
          --transcript) TRANSCRIPT="$2" ;;
        esac
        shift ;;
      --)
        shift
        HARNESS_ARGS=("$@")
        break ;;
      *) die "unknown option $1 (see $0 --help)" ;;
    esac
    shift
  done
  [[ "$RUNS" =~ ^[1-9][0-9]*$ ]] || die "--runs must be a positive whole number"
  [[ "$LABEL" =~ ^[A-Za-z0-9._-]+$ ]] || die "--label may only use letters, digits, . _ -"
  [[ -f "$TRANSCRIPT" ]] || die "no $TRANSCRIPT"
}

# Same commands as scripts/measure-transcribe.sh (default DerivedData). Sets APP.
build_debug() {
  echo "==> Building (Debug)..."
  xcodegen generate
  xcodebuild build -project EchoDiar.xcodeproj -scheme EchoDiar -configuration Debug -quiet
  local products
  products="$(xcodebuild -project EchoDiar.xcodeproj -scheme EchoDiar -configuration Debug \
    -showBuildSettings 2>/dev/null \
    | awk -F' = ' '!found && /^ *BUILT_PRODUCTS_DIR = /{print $2; found=1}')"
  APP="$products/EchoDiar.app"
  [[ -d "$APP" ]] || die "built app not found at $APP"
}

# HEAD's short sha, -dirty when the working tree has changes (untracked files included).
git_tag() {
  local sha
  sha="$(git rev-parse --short HEAD)"
  [[ -z "$(git status --porcelain)" ]] || sha+="-dirty"
  echo "$sha"
}

# next_result_dir: the first free $RESULTS/<label>-chat-<n>, created.
next_result_dir() {
  local n=1
  while [[ -e "$RESULTS/$LABEL-chat-$n" ]]; do n=$((n + 1)); done
  mkdir -p "$RESULTS/$LABEL-chat-$n"
  echo "$RESULTS/$LABEL-chat-$n"
}

refuse_running() {
  local pids
  if pids="$(pgrep -x EchoDiar)"; then
    die "EchoDiar is running (pid $(echo "$pids" | tr '\n' ' ')): quit it first, it would skew the measurement"
  fi
}

# run_failed <dir> <what>: the harness's error from result.json, then exit 1.
run_failed() {
  local error=""
  if [[ -f "$1/result.json" ]]; then
    error="$(/usr/bin/python3 -I -c 'import json, sys; print(json.load(open(sys.argv[1])).get("error") or "")' \
      "$1/result.json")"
  fi
  [[ -z "$error" ]] || echo "harness: $error" >&2
  die "run failed ($2), see $1"
}

# ---------------------------------------------------------------------------------------------------------------
# Subcommands

cmd_run() {
  parse_args "$@"
  refuse_running
  build_debug
  local bin="$APP/Contents/MacOS/EchoDiar" tag out status i
  local dirs=()
  tag="$(git_tag)"
  for ((i = 1; i <= RUNS; i++)); do
    refuse_running
    out="$(next_result_dir)"
    dirs+=("$out")
    echo "==> Run $i/$RUNS -> $out"
    set +e
    "$bin" --background --measure-chat "$TRANSCRIPT" --out "$out" --tag "$tag" ${HARNESS_ARGS[@]+"${HARNESS_ARGS[@]}"} \
      2>&1 | tee "$out/harness.log"
    status="${PIPESTATUS[0]}"
    set -e
    ((status == 0)) || run_failed "$out" "exit $status"
    [[ -f "$out/result.json" ]] || die "no result.json in $out"
  done
  echo
  cmd_report "${dirs[@]}"
}

cmd_report() {
  (($#)) || die "usage: $0 report <result dir>..."
  report_py "$@"
}

case "${1:-}" in
  report)
    shift
    cmd_report "$@" ;;
  -h|--help|help) usage ;;
  *) cmd_run "$@" ;;
esac
