#!/usr/bin/env bash
#
# Arxtic Test Runner
#
# Runs the backend (.NET), doc-core, frontend (Angular) and collab (Node) test suites, and those of the e2e stubs.
# Packaging checks (Helm, compose) run in CI (cloudbuild/ci.yaml); see CONTRIBUTING.md to run them locally.
#
# Usage:
#   ./test.sh          Run all tests
#   ./test.sh -v       Run with verbose output
#   ./test.sh -q       Run with minimal output (quiet mode)
#   ARXTIC_FUZZ_SELECTORS=1000000 ./test.sh   Also run the full million-selector web page fuzz (default 100,000)
#
# Exit codes:
#   0 - All tests passed
#   1 - One or more test suites failed

set -euo pipefail

# Colors for output
RED='\033[0;31m'
GREEN='\033[0;32m'
BLUE='\033[0;34m'
NC='\033[0m' # No Color

# Script directory (repo root)
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# Options
VERBOSE=false
QUIET=false

# Parse arguments
while [[ $# -gt 0 ]]; do
    case $1 in
        -v|--verbose)
            VERBOSE=true
            shift
            ;;
        -q|--quiet)
            QUIET=true
            shift
            ;;
        -h|--help)
            echo "Arxtic Test Runner"
            echo ""
            echo "Usage: $0 [OPTIONS]"
            echo ""
            echo "Options:"
            echo "  -v, --verbose    Show full test output"
            echo "  -q, --quiet      Minimal output (only pass/fail per suite)"
            echo "  -h, --help       Show this help message"
            exit 0
            ;;
        *)
            echo "Unknown option: $1"
            exit 1
            ;;
    esac
done

# Track results
declare -a PASSED=()
declare -a FAILED=()

# Print section header
print_header() {
    if [[ "$QUIET" != "true" ]]; then
        echo ""
        echo -e "${BLUE}══════════════════════════════════════════════════════════════${NC}"
        echo -e "${BLUE}  $1${NC}"
        echo -e "${BLUE}══════════════════════════════════════════════════════════════${NC}"
    fi
}

# Print result
print_result() {
    local name=$1
    local status=$2
    if [[ "$status" == "pass" ]]; then
        echo -e "${GREEN}✓ $name${NC}"
    else
        echo -e "${RED}✗ $name${NC}"
    fi
}

# Run a test suite
run_tests() {
    local name=$1
    local dir=$2
    shift 2
    local cmd=("$@")

    print_header "$name"

    cd "$SCRIPT_DIR/$dir"

    local output
    local exit_code=0

    if [[ "$VERBOSE" == "true" ]]; then
        # Show full output
        "${cmd[@]}" || exit_code=$?
    else
        # Capture output, show on failure
        output=$("${cmd[@]}" 2>&1) || exit_code=$?

        if [[ $exit_code -ne 0 && "$QUIET" != "true" ]]; then
            echo "$output"
        fi
    fi

    if [[ $exit_code -eq 0 ]]; then
        PASSED+=("$name")
        print_result "$name" "pass"
    else
        FAILED+=("$name")
        print_result "$name" "fail"
    fi

    return 0  # Don't exit early, continue running other suites
}

# Check prerequisites
for tool in dotnet npm; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        echo -e "${RED}$tool not found. Install the .NET 10 SDK and Node.js 22.${NC}"
        exit 1
    fi
done

# Main execution
echo -e "${BLUE}Arxtic Test Runner${NC}"

# Backend (.NET). ARXTIC_TEST_POSTGRES adds the database tests; ARXTIC_FUZZ_SELECTORS=1000000 the full selector fuzz.
run_tests "Backend (.NET)" "backend" dotnet test --nologo

# Dependencies are installed on the first run. doc-core comes first: the SPA and collab install a packed copy of its build.
if [[ ! -d "$SCRIPT_DIR/packages/doc-core/node_modules" ]]; then
    (cd "$SCRIPT_DIR/packages/doc-core" && npm ci --no-audit --no-fund && npm run build)
fi
for dir in spa/arxtic collab; do
    if [[ ! -d "$SCRIPT_DIR/$dir/node_modules" ]]; then
        (cd "$SCRIPT_DIR/$dir" && npm ci --no-audit --no-fund)
    fi
done
run_tests "doc-core" "packages/doc-core" npm test
run_tests "Frontend (Angular)" "spa/arxtic" npm test -- --watch=false
# ARXTIC_TEST_POSTGRES also runs collab's integration tests.
run_tests "Collab (Node)" "collab" npm test

# The e2e stubs (no dependencies). The e2e scenarios themselves need a running stack: test/e2e/README.md.
for stub in stub-model connector-stub; do
    run_tests "$stub" "test/$stub" npm test
done

# Summary
echo ""
echo -e "${BLUE}══════════════════════════════════════════════════════════════${NC}"
echo -e "${BLUE}  Summary${NC}"
echo -e "${BLUE}══════════════════════════════════════════════════════════════${NC}"
echo ""

if [[ ${#PASSED[@]} -gt 0 ]]; then
    echo -e "${GREEN}Passed (${#PASSED[@]}):${NC}"
    for suite in "${PASSED[@]}"; do
        echo -e "  ${GREEN}✓ $suite${NC}"
    done
fi

if [[ ${#FAILED[@]} -gt 0 ]]; then
    echo ""
    echo -e "${RED}Failed (${#FAILED[@]}):${NC}"
    for suite in "${FAILED[@]}"; do
        echo -e "  ${RED}✗ $suite${NC}"
    done
    echo ""
    echo -e "${RED}Some tests failed. Run with -v for detailed output.${NC}"
    exit 1
fi

echo ""
echo -e "${GREEN}All tests passed!${NC}"
exit 0
