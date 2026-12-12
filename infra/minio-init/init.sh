#!/bin/sh
set -eu

bucket_url="http://minio:9000/${MINIO_BUCKET_REPORTS:?}"
request() {
    curl --silent --show-error --aws-sigv4 'aws:amz:us-east-1:s3' \
        --user "${MINIO_ROOT_USER:?}:${MINIO_ROOT_PASSWORD:?}" "$@" "$bucket_url"
}

status=$(request --head --output /dev/null --write-out '%{http_code}')
case "$status" in
    200) exit 0 ;;
    404) request --fail --request PUT --data-binary '' --output /dev/null ;;
    *) echo "Bucket check failed (HTTP $status)" >&2; exit 1 ;;
esac
