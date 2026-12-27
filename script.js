const defaultServerUrl = (typeof config !== "undefined" && config.serverUrl)
    ? config.serverUrl.replace(/\/+$/, "")
    : "http://127.0.0.1:4123";

const baseUrl = window.location.protocol.startsWith("http")
    ? window.location.origin
    : defaultServerUrl;

const refreshIntervalMs = (typeof config !== "undefined" && Number.isFinite(config.refreshIntervalMs))
    ? Math.max(500, config.refreshIntervalMs)
    : 1500;

const maxTextLength = (typeof config !== "undefined" && Number.isFinite(config.maxTextLength))
    ? config.maxTextLength
    : 24;

const nowPlayingUrl = `${baseUrl}/api/now-playing`;
const defaultImage = "assets/solid gray.jpg";

const PreloadedIMG = new Image();
PreloadedIMG.src = defaultImage;

const imgElemento = document.getElementById("image");
imgElemento.onerror = () => {
    if (imgElemento.getAttribute("src") !== defaultImage) {
        imgElemento.src = defaultImage;
    }
};

let lastTrack = {
    songName: "",
    artist: "",
    rawSongName: "",
    rawArtist: "",
    coverId: "",
    image: "",
    active: false,
};

let isRefreshing = false;

async function fetchItunesArtwork(query, entity) {
    try {
        const itunesUrl = `https://itunes.apple.com/search?term=${encodeURIComponent(query)}&media=music&entity=${entity}&limit=1`;
        const response = await fetch(itunesUrl);
        if (!response.ok) {
            return null;
        }

        const data = await response.json();
        const artworkUrl = data?.results?.[0]?.artworkUrl100;
        return artworkUrl ? artworkUrl.replace("100x100", "300x300") : null;
    } catch (error) {
        console.warn("Failed to fetch fallback artwork from iTunes:", error);
        return null;
    }
}

async function getSongImage(data) {
    // Priority 1: Native album cover directly from Windows Media Session
    if (data.has_cover && data.cover_id) {
        return `${baseUrl}/api/cover?v=${encodeURIComponent(data.cover_id)}`;
    }

    // Priority 2: iTunes Search API fallback if the player did not provide a thumbnail
    const artistName = data.artist_name || "";
    const trackName = data.track_name || "";
    const releaseName = data.release_name || "";

    const songQuery = `${artistName} ${trackName}`.trim();
    if (songQuery) {
        const songArtwork = await fetchItunesArtwork(songQuery, "song");
        if (songArtwork) {
            return songArtwork;
        }
    }

    if (releaseName) {
        const albumQuery = `${artistName} ${releaseName}`.trim();
        const albumArtwork = await fetchItunesArtwork(albumQuery, "album");
        if (albumArtwork) {
            return albumArtwork;
        }
    }

    // Priority 3: Local fallback image
    return defaultImage;
}

function truncateText(texto, maxCaracteres) {
    if (!texto) {
        return "";
    }
    return texto.length > maxCaracteres ? texto.slice(0, maxCaracteres) + "..." : texto;
}

function showStatusMessage(message) {
    lastTrack = {
        songName: "",
        artist: "",
        rawSongName: "",
        rawArtist: "",
        coverId: "",
        image: defaultImage,
        active: false,
    };

    document.getElementById("artist").innerText = message;
    document.getElementById("song").innerText = "";

    if (imgElemento.getAttribute("src") !== defaultImage) {
        imgElemento.src = defaultImage;
    }
}

async function refreshContent() {
    if (isRefreshing) {
        return;
    }

    isRefreshing = true;

    try {
        const response = await fetch(nowPlayingUrl, { cache: "no-store" });
        if (!response.ok) {
            throw new Error(`HTTP ${response.status} from local widget server`);
        }

        const data = await response.json();

        if (data && data.active && (data.track_name || data.artist_name)) {
            const rawSongName = data.track_name || "";
            const rawArtist = data.artist_name || "";
            const coverId = data.has_cover ? (data.cover_id || "") : "";

            const sameTrack =
                lastTrack.active &&
                rawSongName === lastTrack.rawSongName &&
                rawArtist === lastTrack.rawArtist;

            // Skip redundant cover/DOM work when track and native cover are unchanged
            if (sameTrack && coverId === lastTrack.coverId) {
                return;
            }

            const songName = truncateText(rawSongName, maxTextLength);
            const artist = truncateText(rawArtist, maxTextLength);

            // If only the native Windows cover arrived late, use it directly without re-querying iTunes
            let albumImage;
            if (sameTrack && coverId) {
                albumImage = `${baseUrl}/api/cover?v=${encodeURIComponent(coverId)}`;
            } else {
                albumImage = await getSongImage(data);
            }

            lastTrack = {
                songName: songName,
                artist: artist,
                rawSongName: rawSongName,
                rawArtist: rawArtist,
                coverId: coverId,
                image: albumImage,
                active: true,
            };

            document.getElementById("artist").innerText = artist;
            document.getElementById("song").innerText = songName;

            if (imgElemento.getAttribute("src") !== albumImage) {
                imgElemento.src = albumImage;
            }
        } else {
            showStatusMessage("No music playing.");
        }
    } catch (error) {
        console.error("Failed to fetch local Windows media state:", error);
        showStatusMessage("Widget server is offline.");
    } finally {
        isRefreshing = false;
    }
}

setInterval(refreshContent, refreshIntervalMs);
refreshContent();
