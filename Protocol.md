# The GVFS Protocol (v1)

The GVFS network protocol consists of four operations on three endpoints. In summary:
* `GET /gvfs/objects/{objectId}`
  * Provides a single object in loose-object format
* `POST /gvfs/objects`
  * Provides one or more objects in packfile or streaming loose object format
* `GET /gvfs/prefetch[?lastPackTimestamp={secondsSinceEpoch}]`
  * Provides one or more packfiles of non-blobs and optionally packfile indexes in a streaming format
* `POST /gvfs/sizes`
  * Provides the uncompressed, undeltified size of one or more objects
* `GET /gvfs/config`
  * Provides server-set client configuration options

# `GET /gvfs/objects/{objectId}`
Will return a single object in compressed loose object format, which can be directly
written to `.git/xx/yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy` if desired. The request/response looks
similar to the "Dumb Protocol" as described [here](https://git-scm.com/book/en/v2/Git-Internals-Transfer-Protocols).

# `POST /gvfs/objects`
Will return multiple objects, possibly more than the client requested based on request parameters.

The request consists of a JSON body with the following format:
```
{
    "objectIds" : [ {JSON array of SHA-1 object IDs, as strings} ],
    "commitDepth" : {positive integer}
}
```

For example,
```
{
    "objectIds" : [
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
    ],
    "commitDepth" : 1
}
```

## `Accept: application/x-git-packfile` (the default)

If
* An `Accept` header of  `application/x-git-packfile` is specified, or 
* No `Accept` header is specified

then a git packfile, indexable via `index-pack`, will be returned to the client.

If `objectIds` includes a `commit`, then all `tree`s recursively referenced by that commit are also returned. 
If any other object type is requested (`tree`, `blob`, or `tag`), then only that object will be returned.

`commitDepth` - if the requested object is a `commit`, all parents up to `n` levels deep will be returned, along
with all their trees as previously described. Does not include any `blob`s.

## `Accept: application/x-gvfs-loose-objects`

**NOTE**: This format is currently only supposed by the cache server, not by VSTS.

To enable scenarios where multiple objects are required, but less overhead would be incurred by using pre-existing
loose objects (e.g. on a caching proxy), an alternative, packfile-like response format that contains loose objects 
is also supported.

To receive objects in this format, the client **MUST** supply an `Accept` header of `application/x-gvfs-loose-objects` 
to the `POST /gvfs/objects` endpoint. Otherwise, the response format will be `application/x-git-packfile`.

This format will **NOT** perform any `commit` to `tree` expansion, and will return an error if a `commitDepth`
greater than `1` is supplied. Said another way, this `Accept`/return type has no concept of "implicitly-requested"
objects.

### Version 1
* Integers are signed and little-endian, unless otherwise specified
* Byte offset 0 is the first byte in the file
* Index offset 0 is the first byte in the first element of an array
* `num_objects` represents the variable number of objects in the file/response

```
Count            Size (bytes)    Chunk Description

HEADER
                +-------------------------------------------------------------------------------+
1               |          5 | UTF-8 encoded 'GVFS '                                            |
                |          1 | Unsigned byte version number. Currently, 1.                      |
                +-------------------------------------------------------------------------------+

OBJECT CONTENT
                +-------------------------------------------------------------------------------+
num_objects     |         20 | SHA-1 ID of the object.                                          |
                |          8 | Signed-long length of the object.                                |
                |   variable | Compressed, raw loose object content.                            |
                +-------------------------------------------------------------------------------+

TRAILER
                +-------------------------------------------------------------------------------+
1               |         20 | Zero bytes                                                       |
                +-------------------------------------------------------------------------------+
```

# `GET /gvfs/prefetch[?lastPackTimestamp={secondsSinceEpoch}]`

To enable the reuse of already-existing packfiles and indexes, a custom format for transmitting these files
is supported. The `prefetch` endpoint will return one or more packfiles of **non-blob** objects.  

If the optional `lastPackTimestamp` query parameter is supplied, only packs created by the server
after the specific Unix epoch time (approximately, ±10 minutes or so) will be returned. Generally, these packs 
will contain only objects introduced to the repository after that UTC-based timestamp, but will not contain
**all** objects introduced after that timestamp.

A media-type of `application/x-gvfs-timestamped-packfiles-indexes` will be returned from this endpoint.

## Response format

* Integers are signed and little-endian, unless otherwise specified
* Byte offset 0 is the first byte in the file
* Index offset 0 is the first byte in the first element of an array
* `num_packs` represents the variable number of packs in the file/response

### Version 1

```
Count            Size (bytes)    Chunk Description

HEADER
                +-------------------------------------------------------------------------------+
1               |          5 | UTF-8 encoded 'GPRE '                                            |
                |          1 | Unsigned byte version number. Currently, 1.                      |
                +-------------------------------------------------------------------------------+

CONTENT

                +-------------------------------------------------------------------------------+
1               |          2 | Unsigned short number of packs. `num_packs`.                     |
                +-------------------------------------------------------------------------------+

                +-------------------------------------------------------------------------------+
num_packs       |          8 | Signed-long pack timestamp in seconds since UTC epoch.           |
                |          8 | Signed-long length of the pack.                                  |
                |          8 | Signed-long length of the pack index. -1 indicates no index.     |
                |   variable | Pack contents.                                                   |
                |   variable | Pack index contents.                                             |
                +-------------------------------------------------------------------------------+
```

Packs **MUST** be sent in increasing `timestamp` order. In the case of a failed connection, this allows the 
client to keep the packs it received successfully and "resume" by sending the highest completed timestamp.

### Client acceptance

The client requires complete headers and the exact finite payload lengths.
It rejects duplicate or decreasing timestamps, unsupported negative lengths, arithmetic overflow, and bytes after the declared packs.
Timestamps must fit the UTC range from 1970-01-01 through 9999-12-31.
The client accepts both `-1` and the legacy value `0` for an absent index.
An absent index consumes no payload bytes.

For compatibility with existing responses, the client also accepts an EOF-delimited final pack.
This mode requires `packLength=9223372036854775807` and an absent index (`-1` or `0`).
The client rejects this length for a nonterminal pack or a pack with a supplied index.
A positive-count transport read must return zero before the client accepts the payload boundary.
EOF establishes only this boundary, not pack completeness or content integrity.
The client always requires successful local `git index-pack` and file completion before it publishes this pack.
This requirement applies in both trust modes and with content checks disabled.
Local `git index-pack` rejects truncated packs, checksum errors, and bytes after the pack trailer.
The receive event reports `PackBytes=-1` and `PackLengthKnown=false` for an EOF-delimited pack.
`BytesDownloaded` counts bytes from completed copies, not the sentinel value.
These rules describe client compatibility, not a normative producer specification.

Each download uses fresh staging files.
The client defers publication until it establishes the response disposition.
A disordered response publishes no pair and cannot advance an accepted checkpoint.
Other framing or transfer failures can release only complete accepted predecessor pairs.
The client publishes accepted pairs in timestamp order.
Completed pairs remain staged until publication, so they become visible later during prefetch.
After all completions settle, the client deletes only this attempt's owned unpublished staging files.
Cleanup errors stop retries.
Failed partial publications retain their existing incomplete markers and recovery state.
Conservative marker retention can leave an empty marker after rollback removes the pair.
An incomplete supplied-index transfer requires a new download of the current pair in both trust modes.
An abrupt process stop during response parsing can require a new download of complete predecessor pairs.

The configuration `gvfs.validate-prefetch-packs` defaults to `false`.
This soak gate controls new pack and supplied-index content checks, not the framing requirements.
Disabled mode does not check pack integrity when the client trusts a supplied index.
The configuration `gvfs.trust-pack-indexes` retains its existing default of `true`.

With content checks enabled, the client accepts SHA-1 packs with version 2 or 3 headers.
It checks the header, object-count length bounds, exact received length, and pack trailer hash.
It accepts supplied SHA-1 v2 indexes only after structural and checksum checks.
These checks include fanout order, nondecreasing object IDs and their buckets, exact table lengths, large-offset references, and pack-offset bounds.
The index object count and pack checksum must match the accepted pack.
An unknown index signature does not establish a valid v1 index.
An unsupported or invalid complete index requires local index generation from an accepted pack.
Incomplete framing and local I/O failures do not use that content-error recovery path.

The checks use bounded memory.
Full pack hashes require a sequential pack read.
Index structural checks require linear table reads.
The client checks every large-offset slot, including slots that no offset references.
The 31-bit references limit this table to `2^31` slots.
Index checksum checks also require a sequential index read.
Representative latency measurements remain necessary before default enforcement.
Checksums and offset bounds do not prove object mappings, object boundaries, or CRC correctness against a server that recomputes checksums.
The stronger existing mode, `gvfs.trust-pack-indexes=false`, derives the index locally.
Prefetch index generation and content checks have separate bounded concurrency.
The incomplete markers do not add a crash-recovery or power-loss guarantee.

# `POST /gvfs/sizes`
Will return the uncompressed, undeltified length of the requested objects in JSON format.

The request consists of a JSON body with the following format:
```
[ {JSON array of SHA-1 object IDs, as strings} ]
```

For example, a request of:
```
[
    "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
    "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
]
```

will result in a a response like:
```
[
    {
        "Id" : "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "Size" : 123
    },
    {
        "Id" : "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
        "Size" : 456
    }
]
```

# `GET /gvfs/config`
This optional endpoint will return all server-set GVFS client configuration options. It currently
provides:

* A set of allowed GVFS client version ranges, in order to block older clients from running in 
certain scenarios. For example, a data corruption bug may be found and encouraging clients to 
avoid that version is desirable.
* A list of available cache servers, each describing their url and default-ness with a friendly name
that users can use to inform which cache server to use. Note that the names "None" and "User Defined" 
are reserved by GVFS. Any caches with these names may cause undefined behavior in the GVFS client.

An example response is provided below. Note that the `null` `"Max"` value is only allowed for the last
(or greatest) range, since it logically excludes greater version numbers from having an effect.
```
{
	"AllowedGvfsClientVersions": [{
		"Max": {
			"Major": 0,
			"Minor": 4,
			"Build": 0,
			"Revision": 0
		},
		"Min": {
			"Major": 0,
			"Minor": 2,
			"Build": 0,
			"Revision": 0
		}
	}, {
		"Max": {
			"Major": 0,
			"Minor": 5,
			"Build": 0,
			"Revision": 0
		},
		"Min": {
			"Major": 0,
			"Minor": 4,
			"Build": 17009,
			"Revision": 1
		}
	}, {
		"Max": null,
		"Min": {
			"Major": 0,
			"Minor": 5,
			"Build": 16326,
			"Revision": 1
		}
	}],
	"CacheServers": [{
		"Url": "https://redmond-cache-machine/repo-id",
		"Name": "Redmond",
		"GlobalDefault": true
	}, {
		"Url": "https://dublin-cache-machine/repo-id",
		"Name": "Dublin",
		"GlobalDefault": false
	}]
}
```
