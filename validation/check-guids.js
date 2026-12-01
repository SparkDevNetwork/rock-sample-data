// <copyright>
// Copyright by the Spark Development Network
//
// Licensed under the Rock Community License (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
// http://www.rockrms.com/license
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
// </copyright>
//

/*
    Guid check. Tests, help articles, and demos find Cast people and campuses by Guid, so a Guid that has
    shipped never changes, and its record stays (decision D-guid-check-1). This script compares the Guids in
    this working tree with the Guids in a release tag. It fails when a shipped Guid changed or is gone.

    It checks:
      - every Cast household and person in cast/households/
      - every Cast group in cast/groups/
      - every campus and campus location in configuration/campuses.json

    A record may take a new key or move to another household, as long as its Guid stays. New records need
    nothing.

    Usage:
      node validation/check-guids.js                            compare with the newest release tag in this
                                                                commit's history, other than its own
      node validation/check-guids.js --against v0.1.0-alpha.19  compare with this tag

    It reads the tag from this clone, so the tag must be fetched (git fetch --tags). The merge hook runs it
    before every merge into main, and the release workflow runs it in the Plan job.
    Exits with 1 when a shipped Guid changed or is gone, or when the tag can't be read.
*/

const fs = require( "fs" );
const path = require( "path" );
const { execFileSync } = require( "child_process" );

const ROOT = path.resolve( __dirname, ".." );
const FOLDERS = [ "cast/households", "cast/groups" ];
const CAMPUSES = "configuration/campuses.json";

function git( args, input ) {
    return execFileSync( "git", args, { cwd: ROOT, input, maxBuffer: 256 * 1024 * 1024 } );
}

/**
 * The newest v* tag in HEAD's history that is not on HEAD itself, by the date the tag was made.
 * A release run checks out its own tag, so its own tag is skipped.
 */
function newestReleaseTag() {
    const head = git( [ "rev-parse", "HEAD" ] ).toString().trim();
    const lines = git( [ "for-each-ref", "--merged", "HEAD", "--sort=-creatordate", "--format=%(refname:short)|%(*objectname)|%(objectname)", "refs/tags/v*" ] )
        .toString().trim().split( "\n" ).filter( Boolean );
    for ( const line of lines ) {
        const [ name, peeled, object ] = line.split( "|" );
        if ( ( peeled || object ) !== head ) {
            return name;
        }
    }
    return null;
}

/**
 * Reads the Cast and campus files at a tag, all in one git call.
 */
function readTag( tag ) {
    const paths = git( [ "ls-tree", "-r", "--name-only", tag, "--", ...FOLDERS, CAMPUSES ] )
        .toString().trim().split( "\n" ).filter( p => p.endsWith( ".json" ) );
    const out = git( [ "cat-file", "--batch" ], paths.map( p => `${tag}:${p}` ).join( "\n" ) + "\n" );
    const files = new Map();
    let at = 0;
    for ( const p of paths ) {
        const end = out.indexOf( 10, at );
        const header = out.toString( "utf8", at, end );
        const match = /^\S+ blob (\d+)$/.exec( header );
        if ( !match ) {
            throw new Error( `git could not read ${tag}:${p} (${header}).` );
        }
        const size = Number( match[1] );
        files.set( p, out.toString( "utf8", end + 1, end + 1 + size ) );
        at = end + 1 + size + 1;
    }
    return files;
}

/**
 * Reads the same files from the working tree.
 */
function readWorkingTree() {
    const files = new Map();
    for ( const folder of FOLDERS ) {
        for ( const name of fs.readdirSync( path.join( ROOT, folder ) ).filter( n => n.endsWith( ".json" ) ) ) {
            files.set( `${folder}/${name}`, fs.readFileSync( path.join( ROOT, folder, name ), "utf8" ) );
        }
    }
    files.set( CAMPUSES, fs.readFileSync( path.join( ROOT, CAMPUSES ), "utf8" ) );
    return files;
}

/**
 * Every record with a Guid that the check protects: { kind, key, guid }.
 */
function records( files ) {
    const list = [];
    for ( const [ file, text ] of files ) {
        const data = JSON.parse( text.replace( /^﻿/, "" ) );
        if ( file === CAMPUSES ) {
            for ( const campus of data.campuses ) {
                list.push( { kind: "campus", key: campus.key, guid: campus.guid } );
                if ( campus.location && campus.location.guid ) {
                    list.push( { kind: "campus location", key: campus.key, guid: campus.location.guid } );
                }
            }
        }
        else if ( file.startsWith( "cast/households/" ) ) {
            list.push( { kind: "household", key: data.key, guid: data.guid } );
            for ( const person of data.members || [] ) {
                list.push( { kind: "person", key: `${data.key}/${person.key}`, guid: person.guid } );
            }
        }
        else {
            list.push( { kind: "group", key: data.key, guid: data.guid } );
        }
    }
    return list;
}

const args = process.argv.slice( 2 );
const againstAt = args.indexOf( "--against" );
const tag = againstAt >= 0 ? args[againstAt + 1] : newestReleaseTag();
if ( !tag ) {
    console.log( "ERROR   No release tag to compare with. Run git fetch --tags, or name one with --against." );
    process.exit( 1 );
}

let shipped;
try {
    shipped = records( readTag( tag ) );
}
catch ( e ) {
    console.log( `ERROR   Could not read the Cast and campuses at ${tag}. Check the tag name, or run git fetch --tags.` );
    process.exit( 1 );
}
const current = records( readWorkingTree() );

// Rock stores a Guid without case, so case alone is no change. The Cast validator checks the case.
const byGuid = new Set( current.map( r => `${r.kind}|${String( r.guid ).toUpperCase()}` ) );
const byKey = new Map( current.map( r => [ `${r.kind}|${r.key}`, r ] ) );
const errors = [];
for ( const r of shipped ) {
    if ( byGuid.has( `${r.kind}|${String( r.guid ).toUpperCase()}` ) ) {
        continue;
    }
    const same = byKey.get( `${r.kind}|${r.key}` );
    errors.push( same
        ? `${r.kind} ${r.key}: its Guid changed from ${r.guid} to ${same.guid}. Put ${r.guid} back.`
        : `${r.kind} ${r.key} (${r.guid}) shipped in ${tag} and is gone. Put it back.` );
}

for ( const e of errors ) {
    console.log( `ERROR   ${e}` );
}
const counts = [ "household", "person", "group", "campus", "campus location" ].map( kind => {
    const n = shipped.filter( r => r.kind === kind ).length;
    const plural = kind === "person" ? "people" : kind.endsWith( "s" ) ? `${kind}es` : `${kind}s`;
    return `${n} ${n === 1 ? kind : plural}`;
} );
console.log( `Guids from ${tag}: ${counts.join( ", " )}. ${errors.length} errors.` );
process.exit( errors.length ? 1 : 0 );
