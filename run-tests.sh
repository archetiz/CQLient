#!/usr/bin/env bash
# Builds once, then runs the test groups in parallel.
# "live" needs Docker: it tests against Cassandra and ScyllaDB containers, in parallel. The other groups need no server.
set -uo pipefail
cd "$(dirname "$0")"
# A separate output folder, so a running CQLient or an open IDE cannot lock the files.
out=${CQLIENT_TEST_OUTPUT:-artifacts/test}
dotnet build CQLient.sln --artifacts-path "$out" -v q -clp:NoSummary || exit 1

logs=$(mktemp -d); pids=(); names=()
run() { # name, project, optional filter
  local name=$1 project=$2; shift 2
  dotnet "$out/bin/$project/debug/$project.dll" "$@" >"$logs/$name" 2>&1 &
  pids+=($!); names+=("$name")
}
run core CQLient.Core.Tests
run live CQLient.Integration.Tests
for class in WorkflowTests RenderTests InteractionTests TableViewTests ToolbarTests LayoutTests SessionTests; do run "$class" CQLient.App.Tests -class "CQLient.App.Tests.$class"; done

status=0
for i in "${!pids[@]}"; do
  wait "${pids[$i]}" || { status=1; cat "$logs/${names[$i]}"; }
  echo "${names[$i]}: $(grep -o "Total:.*" "$logs/${names[$i]}" | tail -1)"
done
rm -r "$logs"
exit $status
