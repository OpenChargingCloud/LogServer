import { apiURL,
         nodeAPI,
         request,
         type Certificate        as NodeCertificate,
         type CertificateImport  as NodeCertificateImport,
         type CertificateStore   as NodeCertificateStore,
         type NodeConfiguration,
         type NodeMe,
         type NodeResource,
         type NodeStatus,
         type Operation }  from '@node/api/client';


// What every node answers - the log, name resolution, the time, the store,
// who is signed in - and how it is asked are WWCP_Node's, and every page here
// reads them from this module. What follows is what a log server says of its
// own: its resources, its configuration's own section, the kinds its store
// keeps - and the uploads, below "/logServer".
export * from '@node/api/client';


/**
 * What a role may be allowed to touch on this log server: what every node
 * has, and the uploads - read, listed and downloaded; edited, removed - the
 * uploaders - read, listed; edited, made, given a new password, taken away -
 * and uploading itself, which charging stations run.
 */
export type Resource = NodeResource | 'uploads' | 'uploaders' | 'upload';

/** What somebody signed in to this log server may do: an operation on a resource, written "uploads:edit". */
export type Permission = `${Resource}:${Operation}`;

/** Who is signed in to the web interface. */
export type Me = NodeMe<Resource>;

/** How the node is doing right now: what every node says. */
export type Status = NodeStatus;

/**
 * What the log server is made of: every node's sections, and its own. Only
 * the shape the Configuration page relies on is named; the fields of each
 * section are drawn from whatever the server sends.
 */
export interface Configuration extends NodeConfiguration {
    logServer:  Record<string, unknown>;
}

/** What a certificate in the node's own store is for: the four kinds of TLS. */
export type CertificateKind = 'tlsRoot' | 'clientRoot' | 'tlsServer' | 'tlsIdentity';

/** One certificate in the node's own store. */
export type Certificate = NodeCertificate<CertificateKind>;

/** What an import into the node's own store sends. */
export type CertificateImport = NodeCertificateImport<CertificateKind>;

/** The node's own store, grouped the way it is shown. */
export type CertificateStore = NodeCertificateStore<CertificateKind>;


/** How a file arrived. */
export type UploadProtocol = 'HTTP' | 'SFTP';

/** One file uploaded, and what is known about how it came. */
export interface Upload {
    /** Its number: one above the one before, never reused. */
    id:               number;
    /** When it was complete and kept - "2026-11-24T10:15:00.123Z". */
    timestamp:        string;
    protocol:         UploadProtocol;
    /** The account it was uploaded under, or "anonymous". */
    uploader:         string;
    /** The charging station it is from: as the path of an HTTP upload names it, the uploader otherwise. */
    chargingStation:  string;
    /** The name it was uploaded as. */
    fileName:         string;
    /** Where it is kept, below the uploads directory. */
    storedAs:         string;
    /** In bytes. */
    size:             number;
    /** In lower-case hex. */
    sha256:           string;
    /** Where it came from. */
    remoteAddress:    string;
    /** What an HTTP upload said it was. */
    contentType?:     string;
    /** What an HTTP upload said it was sent with. */
    userAgent?:       string;
}

/** Which uploads are asked for: GET /logServer/uploads. */
export interface UploadFilter {
    uploader?:         string;
    chargingStation?:  string;
    /** Substring search across file name, station, uploader, SHA-256, IP, protocol or #id. */
    search?:           string;
    /** ISO 8601: at or after. */
    since?:            string;
    /** ISO 8601: before. */
    until?:            string;
    order?:            'newest' | 'oldest';
    skip?:             number;
    take?:             number;
}

/** What GET /logServer/uploads answers. */
export interface Uploads {
    /** How many match the filter in all. */
    total:             number;
    /** Those of them asked for, in the order asked for. */
    uploads:           Upload[];
    /** Every account that ever uploaded - for the filter to offer. */
    uploaders:         string[];
    /** Every charging station ever uploaded of - for the filter to offer. */
    chargingStations:  string[];
}

/** What kind of file an upload turns out to be on inspection. */
export type UploadKind = 'zip' | 'tar.gz' | 'tar' | 'gzip' | 'text' | 'binary';

/** One file inside an uploaded archive (.zip, .tar, .tar.gz). */
export interface ArchiveEntry {
    path:             string;
    size:             number;
    compressedSize?:  number;
    modified?:        string;
}

/** What GET /logServer/uploads/{id}/inspect answers. */
export interface UploadInspection {
    id:                number;
    fileName:          string;
    size:              number;
    kind:              UploadKind;
    entries:           ArchiveEntry[];
    entriesTruncated:  boolean;
}

/** Which end of a large log file a preview asks for. */
export type PreviewMode = 'head' | 'tail';

/** What GET /logServer/uploads/{id}/preview answers. */
export interface UploadPreview {
    id:          number;
    name:        string;
    binary:      boolean;
    totalSize:   number;
    shownBytes:  number;
    truncated:   boolean;
    mode:        PreviewMode;
    text:        string | null;
}

/** The certificate the upload port shows - its own, not the web interface's. */
export interface UploadPortCertificate {
    /** "store", or "files". */
    certificate:  string;
    fullchain:    string | null;
    privateKey:   string | null;
    /** The label of the store's identity shown. */
    label:        string | null;
    /** The subject of the certificate shown, or null while there is none. */
    shows:        string | null;
    thumbprint:   string | null;
    notAfter:     string | null;
    /** Why nothing, or not the newest, is shown. */
    problem:      string | null;
}

/** How TLS client certificates are checked on the HTTP upload port. */
export type UploadClientCertificateMode = 'off' | 'allow' | 'require';

/** The port HTTP uploads are taken on. */
export interface UploadPort {
    listening:            boolean;
    /** The root charging stations are told to upload below: "publicURL", or a guess. */
    url:                  string;
    /** What "logServer.publicURL" says, or null where the URL is guessed. */
    publicURL:            string | null;
    /** Where the port listens: "http://any:8363/". */
    listen:               string;
    tls:                  boolean;
    clientCertificates?:  UploadClientCertificateMode;
    certificate:          UploadPortCertificate | null;
    /** How long one upload may take, in seconds. */
    timeout:              number;
    anonymous:            boolean;
    refused:              number;
}

/** How the log server stands: GET /logServer. */
export interface LogServerStatus {
    /** The directory the uploads are kept in. */
    directory:             string;
    /** The port HTTP uploads are taken on, or null where they are not. */
    http:                  UploadPort | null;
    /** SFTP on the SSH server, or null where uploads are not taken over it. */
    sftp:                  { serving: boolean; port: number | null; path: string; passwords: boolean; refused?: number } | null;
    /** In bytes. */
    maxFileSize:           number;
    maxTotalSize?:         number | null;
    maxUploads?:           number | null;
    maxStationSize?:       number | null;
    maxUploadsPerStation?: number | null;
    retentionDays?:        number | null;
    minFreeSpace?:         number | null;
    maxUploadsPerMinute?:  number | null;
    evictOldest?:          boolean;
    freeSpace?:            number | null;
    uploads:               number;
    /** In bytes. */
    totalSize:             number;
    evicted?:              number;
    expired?:              number;
    uploaders:             number;
    chargingStations:      number;
    latest:                Upload | null;
    waitingForRestart?:    string[];
    overriddenBySwitches?: string[];
}

/** The "logServer" section as it is in effect - the switches of this start included. */
export interface LogServerSettings {
    directory:             string;
    http:                  boolean;
    httpListen:            string;
    httpPort:              number;
    /** As the "web" section's "tls": { certificate: "store" | { fullchain, privateKey } }, or null for plain HTTP. */
    tls:                   { certificate?: string | { fullchain: string; privateKey?: string } } | null;
    clientCertificates?:   UploadClientCertificateMode;
    publicURL:             string | null;
    /** In seconds. */
    httpUploadTimeout:     number;
    anonymousHTTP:         boolean;
    sftp:                  boolean;
    maxFileSize:           number;
    maxTotalSize:          number | null;
    maxUploads:            number | null;
    maxStationSize:        number | null;
    maxUploadsPerStation:  number | null;
    retentionDays:         number | null;
    minFreeSpace:          number | null;
    maxUploadsPerMinute:   number | null;
    evictOldest:           boolean;
}

/** Fields sent to PUT /logServer/settings. */
export type LogServerSettingsPatch = Partial<LogServerSettings>;

/** What PUT /logServer/settings answers. */
export interface LogServerSettingsUpdated {
    said:                  string;
    settings:              LogServerSettings;
    configured:            LogServerSettings;
    status:                LogServerStatus;
    waitingForRestart:     string[];
    overriddenBySwitches:  string[];
}

/** One authorized SSH public key of an uploader account. */
export interface UploaderSSHKey {
    fingerprint:  string;
    algorithm:    string;
    comment:      string;
    label:        string | null;
    created:      string;
    createdBy:    string | null;
}

/** An account in the uploader role. */
export interface Uploader {
    id:               string;
    name:             string;
    disabled:         boolean;
    anyStation?:      boolean;
    allowedStations?: string[];
    uploads:          number;
    lastUpload:       string | null;
    sshKeys?:         UploaderSSHKey[];
}

/** What POST /logServer/uploads/remove answers. */
export interface BulkRemoveUploadsResult {
    removed:     number;
    freedBytes:  number;
    ids:         number[];
    said:        string;
}

/** What a change of the uploaders answers: what it said, the password where one was made - once - and the uploaders as they are now. */
export interface UploadersChanged {
    said:       string;
    uploader:   string | null;
    password:   string | null;
    uploaders:  Uploader[];
}


/** The query string of a filter: only what it says. */
function queryOf(Filter: Record<string, unknown>): string {

    const query = new URLSearchParams();

    for (const [key, value] of Object.entries(Filter))
        if (value !== undefined && value !== null && value !== '')
            query.set(key, String(value));

    const text = query.toString();

    return text.length > 0 ? `?${text}` : '';

}


/** How the log server is asked: the routes every node has, typed with the server's own of them, and the uploads. */
export const api = {

    ...nodeAPI<{ me: Me; status: Status; configuration: Configuration; kind: CertificateKind; store: CertificateStore }>(),

    logServer: {

        status:          ()                                    => request<LogServerStatus>          ('GET',  '/logServer'),
        settings:        ()                                    => request<LogServerSettings>        ('GET',  '/logServer/settings'),
        updateSettings:  (Patch: LogServerSettingsPatch)       => request<LogServerSettingsUpdated> ('PUT',  '/logServer/settings', Patch),
        uploads:         (Filter: UploadFilter)                => request<Uploads>                  ('GET',  '/logServer/uploads' + queryOf({ ...Filter })),
        inspectUpload:   (Id: number)                          => request<UploadInspection>         ('GET',  `/logServer/uploads/${Id}/inspect`),
        previewUpload:   (Id:        number,
                          Options?:  { entry?: string; mode?: PreviewMode; maxBytes?: number }) =>
                                                                  request<UploadPreview>            ('GET',  `/logServer/uploads/${Id}/preview` + queryOf({ ...Options })),
        removeUpload:    (Id: number)                          => request<{ said: string }>         ('POST', `/logServer/uploads/${Id}/remove`, {}),
        removeUploads:   (Criteria: { ids?: number[]; chargingStation?: string; olderThanDays?: number }) =>
                                                                  request<BulkRemoveUploadsResult>  ('POST', '/logServer/uploads/remove', Criteria),

        /** Where the file of an upload is: to save, or with Inline to read in the browser as text. */
        fileURL:         (Id: number, Inline = false) => apiURL(`/logServer/uploads/${Id}/file${Inline ? '?inline=true' : ''}`),

        /** Where a .zip bundle of several uploads is streamed from. */
        archiveURL:      (Ids: number[]) => apiURL('/logServer/uploads/archive' + queryOf({ ids: Ids.join(',') })),

        /** Where one file inside an uploaded archive is: to save, or with Inline to read in the browser as text. */
        entryURL:        (Id: number, Path: string, Inline = false) =>
                             apiURL(`/logServer/uploads/${Id}/entry` + queryOf({ path: Path, inline: Inline ? 'true' : undefined })),

        uploaders:       () => request<Uploader[]>('GET', '/logServer/uploaders'),
        addUploader:     (Id:       string,
                          Name?:    string,
                          SshKey?:  string,
                          Options?: { anyStation?: boolean; allowedStations?: string[] }) => {
                             const body: Record<string, unknown> = { id: Id };
                             if (Name   !== undefined && Name.length   > 0) body.name   = Name;
                             if (SshKey !== undefined && SshKey.length > 0) body.sshKey = SshKey;
                             if (Options?.anyStation === true)
                                 body.anyStation = true;
                             else if (Options?.allowedStations !== undefined && Options.allowedStations.length > 0)
                                 body.allowedStations = Options.allowedStations;
                             return request<UploadersChanged>('POST', '/logServer/uploaders', body);
                         },
        setUploaderStations: (Id:       string,
                              Options:  { anyStation: boolean; allowedStations?: string[] }) =>
                                 request<UploadersChanged>('POST', '/logServer/uploaders/stations', {
                                     id:              Id,
                                     anyStation:      Options.anyStation,
                                     allowedStations: Options.anyStation ? [] : (Options.allowedStations ?? [])
                                 }),
        newPassword:     (Id: string) => request<UploadersChanged>('POST', '/logServer/uploaders/password', { id: Id }),
        disableUploader: (Id: string) => request<UploadersChanged>('POST', '/logServer/uploaders/disable',  { id: Id }),
        enableUploader:  (Id: string) => request<UploadersChanged>('POST', '/logServer/uploaders/enable',   { id: Id }),
        addUploaderSSHKey:    (Id: string, Key: string, Label?: string) => {
                                  const body: Record<string, string> = { id: Id, key: Key };
                                  if (Label !== undefined && Label.length > 0) body.label = Label;
                                  return request<UploadersChanged>('POST', '/logServer/uploaders/sshKeys', body);
                              },
        removeUploaderSSHKey: (Id: string, Fingerprint: string) =>
                                  request<UploadersChanged>('POST', '/logServer/uploaders/sshKeys/remove', { id: Id, fingerprint: Fingerprint }),
        removeUploader:  (Id: string) => request<UploadersChanged>('POST', '/logServer/uploaders/remove', { id: Id })

    }

};
