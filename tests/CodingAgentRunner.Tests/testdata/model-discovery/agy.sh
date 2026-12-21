#!/bin/sh
case "$1" in
    --version) printf '1.4.0\n' ;;
    models) printf 'gemini-4-argon-low\tGemini 4 Argon (Low)\n' ;;
    *) exit 9 ;;
esac
