#!/usr/bin/env bash

# Deployment arguments deliberately allow a repository (optional registry port)
# and a digest, not a tag, Compose interpolation, or shell/YAML metacharacters.
is_image_digest_reference() {
    local reference=${1:-}
    [[ "$reference" =~ ^([a-z0-9]+([.-]+[a-z0-9]+)*(:[0-9]+)?/)?[a-z0-9]+([._-]+[a-z0-9]+)*(/[a-z0-9]+([._-]+[a-z0-9]+)*)*@sha256:[a-f0-9]{64}$ ]]
}
