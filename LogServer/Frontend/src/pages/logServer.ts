import { api,
         type LogServerSettings,
         type LogServerSettingsPatch,
         type LogServerStatus,
         type UploadClientCertificateMode } from '../api/client';
import { auth } from '../auth';
import { durationOf, sizeOf, thisHost } from '../format';
import type { Page } from '@node/router';
import { mayButNot, reloadButton, shell } from '@node/shell';
import { errorMessage, field, formatSince, formatTimestamp, isChecked, numberField, whileSaving } from '@node/ui';
import { anyFormTypedSinceDrawn, unsaved } from '@node/unsaved';
import { html, nothing, render, type TemplateResult } from '@node/view';

/**
 * How the log server takes uploads - by HTTP PUT on a port of its own, and
 * over SFTP on the SSH server - with what a charging station is told to
 * upload to, and what it keeps.
 *
 * Read-only: where uploads are taken is the "logServer" section's to say, and
 * who may upload the Uploaders page's.
 */
export const logServerPage: Page = {

    title: 'Log server',

    render({ root }) {

        const content = shell(root, {
            active:    '/logServer',
            title:     'Log server',
            subtitle:  'how the log files of charging stations arrive here.',
            actions:   reloadButton(() => load())
        });

        render(content, html`<div class="loading">Loading ...</div>`);

        const mayConfigure = auth.can('configuration', 'edit');

        let cancelled = false;
        let currentStatus: LogServerStatus | null = null;
        let currentSettings: LogServerSettings | null = null;


        function draw(): void {

            if (currentStatus === null || currentSettings === null)
                return;

            render(content, html`
                ${mayConfigure ? nothing : html`
                    <div class="notice">
                        ${mayButNot('look at the log server settings', 'change them')}
                    </div>
                `}
                <div class="cards">
                    ${keptCard(currentStatus)}
                    ${httpCard(currentStatus)}
                    ${sftpCard(currentStatus)}
                </div>
                <div class="cards stacked">
                    ${settingsCard(currentSettings, currentStatus)}
                </div>
            `);

        }


        function httpCard(Status: LogServerStatus): TemplateResult {

            const http = Status.http;

            if (http === null)
                return html`
                    <section class="card" id="http-uploads">
                        <h2><i class="fa-solid fa-upload"></i> HTTP uploads <span class="chip">off</span></h2>
                        <p class="hint">The "logServer" section says "http": false: nothing is taken by HTTP PUT.</p>
                    </section>
                `;

            // What charging stations are told: "publicURL", or the log server's
            // guess - the same the banner says.
            const url          = http.url;
            const behindProxy  = !http.tls && url.startsWith('https:');
            const certificate  = http.certificate;
            const mtls         = http.clientCertificates ?? 'off';

            return html`
                <section class="card" id="http-uploads">

                    <h2><i class="fa-solid fa-upload"></i> HTTP uploads
                        <span class="chip ${http.listening ? 'ok' : 'bad'}">${http.listening ? 'listening' : 'not listening'}</span>
                        ${http.tls          ? html`<span class="chip on">TLS</span>`
                        : behindProxy       ? html`<span class="chip">TLS at a proxy</span>`
                        :                     html`<span class="chip warn">plain HTTP</span>`}
                        ${mtls === 'require' ? html`<span class="chip on">mTLS required</span>`
                        : mtls === 'allow'   ? html`<span class="chip">mTLS optional</span>`
                        : nothing}
                    </h2>

                    <div class="kv-list">
                        <div class="kv"><span class="k">Upload to</span><span class="v"><code>${url}&lt;charging station&gt;/&lt;file name&gt;</code>
                            ${http.publicURL === null ? html` <span class="muted">(guessed - "publicURL" says it)</span>` : nothing}</span></div>
                        <div class="kv"><span class="k">Listening on</span><span class="v"><code>${http.listen}</code></span></div>
                        ${certificate === null ? nothing : html`
                            <div class="kv"><span class="k">Certificate</span><span class="v">${certificate.shows === null
                                ? html`<strong>none to show</strong> - every connection is refused: ${certificate.problem}`
                                : html`${certificate.shows}, until ${formatTimestamp(certificate.notAfter ?? '')},
                                       <span class="muted">from ${certificate.certificate === 'store'
                                           ? `the certificate store${certificate.label !== null ? ` ('${certificate.label}')` : ''}`
                                           : certificate.fullchain}</span>`}</span></div>
                        `}
                        <div class="kv"><span class="k">Signed in</span><span class="v">${mtls === 'require'
                            ? html`with a TLS client certificate chaining to an active <code>clientRoot</code> CA`
                            : mtls === 'allow'
                                  ? html`with a TLS client certificate (<code>clientRoot</code>) or ${http.anonymous ? html`uploader credentials / <strong>anonymous</strong>` : 'uploader credentials (HTTP Basic Auth)'}`
                                  : http.anonymous
                                        ? html`with the credentials of an uploader - or <strong>without any</strong>: "anonymousHTTP" is true`
                                        : 'with the credentials of an uploader, by HTTP Basic Auth'}</span></div>
                        <div class="kv"><span class="k">Largest file</span><span class="v">${sizeOf(Status.maxFileSize)}, written to the disk as it arrives</span></div>
                        <div class="kv"><span class="k">Longest upload</span><span class="v">${durationOf(http.timeout)}</span></div>
                        <div class="kv"><span class="k">Refused</span><span class="v">${http.refused} since the start</span></div>
                    </div>

                    <p class="hint">
                        What a charging station is given as the location of OCPP's GetLog or GetDiagnostics - with the
                        credentials of its account in it, and the station in the path:
                    </p>
                    <pre class="ask-with">${url.replace('://', '://CS001:<password>@')}CS001/</pre>

                    <p class="hint">Or, to try it by hand:</p>
                    <pre class="ask-with">curl -u CS001:&lt;password&gt; -T diagnostics.zip ${url}CS001/diagnostics.zip</pre>

                    ${http.tls || behindProxy ? nothing : html`
                        <p class="hint warn-line">
                            Over plain HTTP the file and the password cross the network in the clear. Give the upload
                            port a certificate of its own ("logServer.tls"), or put a proxy that speaks TLS in front
                            and say its "https" URL in "logServer.publicURL".
                        </p>
                    `}

                </section>
            `;

        }


        function sftpCard(Status: LogServerStatus): TemplateResult {

            const sftp = Status.sftp;

            if (sftp === null)
                return html`
                    <section class="card" id="sftp-uploads">
                        <h2><i class="fa-solid fa-terminal"></i> SFTP uploads <span class="chip">off</span></h2>
                        <p class="hint">The "logServer" section says "sftp": false: nothing is taken over SFTP.</p>
                    </section>
                `;

            const port = sftp.port ?? 22;

            return html`
                <section class="card" id="sftp-uploads">

                    <h2><i class="fa-solid fa-terminal"></i> SFTP uploads
                        <span class="chip ${sftp.serving ? 'ok' : 'bad'}">${sftp.serving ? 'served' : 'not served'}</span>
                    </h2>

                    <div class="kv-list">
                        <div class="kv"><span class="k">Upload to</span><span class="v"><code>sftp://${thisHost()}:${port}${sftp.path}/</code></span></div>
                        <div class="kv"><span class="k">Signed in</span><span class="v">${sftp.passwords
                            ? 'as an uploader, with its password or one of its SSH keys'
                            : html`as an uploader, with one of its SSH keys - passwords open nothing, since the "ssh" section does not say "passwords": true`}</span></div>
                        <div class="kv"><span class="k">Largest file</span><span class="v">${sizeOf(Status.maxFileSize)}</span></div>
                        ${sftp.refused !== undefined ? html`
                            <div class="kv"><span class="k">Refused</span><span class="v">${sftp.refused} since the start</span></div>
                        ` : nothing}
                    </div>

                    ${sftp.serving ? nothing : html`
                        <p class="hint warn-line">
                            The node serves no SFTP: its SSH server is off, or the "ssh" section says "sftp": false. See SSH server.
                        </p>
                    `}

                    <p class="hint">
                        The charging station is the uploader it signs in as - or a subfolder
                        <code>${sftp.path}/&lt;charging station&gt;/&lt;file name&gt;</code> for a multi-station back end.
                        Every file put in ${sftp.path} is taken in at once, while "&lt;name&gt;.part" is held privately for
                        its session and taken in when renamed to "&lt;name&gt;".
                    </p>
                    <pre class="ask-with">sftp -P ${port} CS001@${thisHost()}
sftp&gt; put diagnostics.zip ${sftp.path}/</pre>

                </section>
            `;

        }


        function keptCard(Status: LogServerStatus): TemplateResult {

            const latest  = Status.latest;
            const quotas  = quotasOf(Status);

            return html`
                <section class="card" id="kept">

                    <h2><i class="fa-solid fa-box-archive"></i> Kept</h2>

                    <div class="kv-list">
                        <div class="kv"><span class="k">Uploads</span><span class="v">${Status.uploads} <span class="muted">(${sizeOf(Status.totalSize)})</span></span></div>
                        <div class="kv"><span class="k">Charging stations</span><span class="v">${Status.chargingStations}</span></div>
                        <div class="kv"><span class="k">Uploaders</span><span class="v">${Status.uploaders} that uploaded</span></div>
                        <div class="kv"><span class="k">Directory</span><span class="v"><code>${Status.directory}</code>
                            ${Status.freeSpace != null ? html` <span class="muted">(${sizeOf(Status.freeSpace)} free)</span>` : nothing}</span></div>
                        ${quotas.length > 0 ? html`
                            <div class="kv"><span class="k">Limits</span><span class="v">${quotas.join(', ')}
                                <span class="muted">(${Status.evictOldest ? 'evicts oldest' : 'refuses when full'})</span></span></div>
                        ` : nothing}
                        ${(Status.evicted ?? 0) > 0 || (Status.expired ?? 0) > 0 ? html`
                            <div class="kv"><span class="k">Cleaned up</span><span class="v">${Status.evicted ?? 0} evicted, ${Status.expired ?? 0} expired since the start</span></div>
                        ` : nothing}
                        <div class="kv"><span class="k">Newest</span><span class="v">${latest === null
                            ? 'nothing uploaded yet'
                            : html`'${latest.fileName}' of ${latest.chargingStation}, ${sizeOf(latest.size)} by ${latest.protocol},
                                   ${formatTimestamp(latest.timestamp)} <span class="muted">(${formatSince(latest.timestamp)})</span>`}</span></div>
                    </div>

                    <p class="hint"><a href="logServer/uploads">All uploads</a></p>

                </section>
            `;

        }


        function settingsCard(Settings: LogServerSettings, Status: LogServerStatus): TemplateResult {

            const waiting     = Status.waitingForRestart    ?? [];
            const overridden  = Status.overriddenBySwitches ?? [];

            return html`
                <section class="card" id="settings-card">

                    <h2><i class="fa-solid fa-sliders"></i> Runtime settings</h2>

                    <p class="hint">
                        Saved to the <code>logServer</code> section of <code>configuration.json</code> and applied at once.
                        Leave an optional limit empty for none.
                    </p>

                    ${waiting.length > 0 ? html`
                        <p class="hint warn-line" id="waiting-for-restart">
                            Waiting for a restart to take effect: <code>${waiting.join(', ')}</code>.
                        </p>
                    ` : nothing}

                    ${overridden.length > 0 ? html`
                        <p class="hint" id="overridden-by-switches">
                            Overridden by command-line switches of this start: <code>${overridden.join(', ')}</code>.
                        </p>
                    ` : nothing}

                    <form id="logserver-settings" class="form-stack" @submit=${onSaveSettings}>

                        <div class="settings-switches">
                            <label class="checkbox-line">
                                <input type="checkbox" name="http" .checked=${Settings.http} ?disabled=${!mayConfigure} />
                                Accept HTTP PUT uploads
                            </label>
                            <label class="checkbox-line">
                                <input type="checkbox" name="sftp" .checked=${Settings.sftp} ?disabled=${!mayConfigure} />
                                Accept SFTP uploads
                            </label>
                            <label class="checkbox-line">
                                <input type="checkbox" name="anonymousHTTP" .checked=${Settings.anonymousHTTP} ?disabled=${!mayConfigure} />
                                Allow anonymous HTTP uploads
                            </label>
                            <label class="checkbox-line">
                                <input type="checkbox" name="evictOldest" .checked=${Settings.evictOldest} ?disabled=${!mayConfigure} />
                                Evict oldest upload(s) when a quota is reached
                            </label>
                        </div>

                        <div class="settings-grid">

                            <label>TLS client certificates (mTLS)
                                <select name="clientCertificates" ?disabled=${!mayConfigure}>
                                    <option value="off"     ?selected=${(Settings.clientCertificates ?? 'off') === 'off'}>off (no client certificate asked)</option>
                                    <option value="allow"   ?selected=${Settings.clientCertificates === 'allow'}>allow (optional mTLS + HTTP Basic fallback)</option>
                                    <option value="require" ?selected=${Settings.clientCertificates === 'require'}>require (mandatory mTLS via clientRoot CA)</option>
                                </select>
                            </label>

                            <label>Public upload URL
                                <input type="url" name="publicURL" autocomplete="off" spellcheck="false"
                                       placeholder="Guessed from listen address"
                                       .defaultValue=${Settings.publicURL ?? ''}
                                       ?disabled=${!mayConfigure} />
                            </label>

                            <label>HTTP upload timeout (seconds)
                                <input type="number" name="httpUploadTimeout" min="1" max="86400" required
                                       .defaultValue=${String(Settings.httpUploadTimeout)}
                                       ?disabled=${!mayConfigure} />
                            </label>

                            <label>Max file size (bytes)
                                <input type="number" name="maxFileSize" min="1" required
                                       .defaultValue=${String(Settings.maxFileSize)}
                                       ?disabled=${!mayConfigure} />
                            </label>

                            <label>Max total store size (bytes)
                                <input type="number" name="maxTotalSize" min="1" placeholder="unlimited"
                                       .defaultValue=${Settings.maxTotalSize !== null ? String(Settings.maxTotalSize) : ''}
                                       ?disabled=${!mayConfigure} />
                            </label>

                            <label>Max total uploads
                                <input type="number" name="maxUploads" min="1" placeholder="unlimited"
                                       .defaultValue=${Settings.maxUploads !== null ? String(Settings.maxUploads) : ''}
                                       ?disabled=${!mayConfigure} />
                            </label>

                            <label>Max station size (bytes)
                                <input type="number" name="maxStationSize" min="1" placeholder="unlimited"
                                       .defaultValue=${Settings.maxStationSize !== null ? String(Settings.maxStationSize) : ''}
                                       ?disabled=${!mayConfigure} />
                            </label>

                            <label>Max uploads per station
                                <input type="number" name="maxUploadsPerStation" min="1" placeholder="unlimited"
                                       .defaultValue=${Settings.maxUploadsPerStation !== null ? String(Settings.maxUploadsPerStation) : ''}
                                       ?disabled=${!mayConfigure} />
                            </label>

                            <label>Retention (days)
                                <input type="number" name="retentionDays" min="1" max="36500" placeholder="kept until removed"
                                       .defaultValue=${Settings.retentionDays !== null ? String(Settings.retentionDays) : ''}
                                       ?disabled=${!mayConfigure} />
                            </label>

                            <label>Min free disk space (bytes)
                                <input type="number" name="minFreeSpace" min="1" placeholder="no floor"
                                       .defaultValue=${Settings.minFreeSpace !== null ? String(Settings.minFreeSpace) : ''}
                                       ?disabled=${!mayConfigure} />
                            </label>

                            <label>Max uploads per minute
                                <input type="number" name="maxUploadsPerMinute" min="1" max="100000" placeholder="unlimited"
                                       .defaultValue=${Settings.maxUploadsPerMinute !== null ? String(Settings.maxUploadsPerMinute) : ''}
                                       ?disabled=${!mayConfigure} />
                            </label>

                        </div>

                        <div class="form-actions">
                            <button type="submit" class="btn primary" ?disabled=${!mayConfigure}>Save settings</button>
                            <span id="logserver-settings-note"  class="form-notice" role="status"></span>
                            <span id="logserver-settings-error" class="form-error"  role="alert"></span>
                        </div>

                    </form>

                </section>
            `;

        }


        function optionalInt(Form: HTMLFormElement, Name: string): number | null {
            const value = numberField(Form, Name);
            return Number.isNaN(value) ? null : value;
        }


        async function onSaveSettings(Event: SubmitEvent): Promise<void> {

            Event.preventDefault();

            const form     = Event.currentTarget as HTMLFormElement;
            const timeout  = numberField(form, 'httpUploadTimeout');
            const maxFile  = numberField(form, 'maxFileSize');
            const certMode = field(form, 'clientCertificates') as UploadClientCertificateMode;
            const pubURL   = field(form, 'publicURL');

            const patch: LogServerSettingsPatch = {
                http:                  isChecked(form, 'http'),
                sftp:                  isChecked(form, 'sftp'),
                anonymousHTTP:         isChecked(form, 'anonymousHTTP'),
                evictOldest:           isChecked(form, 'evictOldest'),
                clientCertificates:    certMode === 'allow' || certMode === 'require' ? certMode : 'off',
                publicURL:             pubURL.length > 0 ? pubURL : null,
                httpUploadTimeout:     Number.isNaN(timeout) ? undefined : timeout,
                maxFileSize:           Number.isNaN(maxFile) ? undefined : maxFile,
                maxTotalSize:          optionalInt(form, 'maxTotalSize'),
                maxUploads:            optionalInt(form, 'maxUploads'),
                maxStationSize:        optionalInt(form, 'maxStationSize'),
                maxUploadsPerStation:  optionalInt(form, 'maxUploadsPerStation'),
                retentionDays:         optionalInt(form, 'retentionDays'),
                minFreeSpace:          optionalInt(form, 'minFreeSpace'),
                maxUploadsPerMinute:   optionalInt(form, 'maxUploadsPerMinute')
            };

            const note   = content.querySelector<HTMLElement>('#logserver-settings-note');
            const error  = content.querySelector<HTMLElement>('#logserver-settings-error');

            if (note  !== null) note.textContent  = '';
            if (error !== null) error.textContent = '';

            try
            {
                const updated    = await whileSaving(content, note, () => api.logServer.updateSettings(patch));
                currentStatus    = updated.status;
                currentSettings  = updated.settings;
                draw();

                const said = content.querySelector<HTMLElement>('#logserver-settings-note');
                if (said !== null)
                    said.textContent = updated.said;
            }
            catch (problem)
            {
                if (error !== null)
                    error.textContent = errorMessage(problem);
            }

        }


        async function load(): Promise<void> {

            try
            {

                const [ status, settings ] = await Promise.all([
                    api.logServer.status(),
                    api.logServer.settings()
                ]);

                if (cancelled)
                    return;

                currentStatus    = status;
                currentSettings  = settings;
                draw();

            }
            catch (problem)
            {
                if (!cancelled)
                    render(content, html`
                        <div class="error-box">The log server could not be asked: ${errorMessage(problem)}</div>
                    `);
            }

        }

        const release = unsaved.heldBy(() => anyFormTypedSinceDrawn(content));

        void load();

        return () => { cancelled = true; release(); };

    }

};


function quotasOf(Status: LogServerStatus): string[] {

    const quotas: string[] = [];

    if (Status.maxTotalSize         != null) quotas.push(`at most ${sizeOf(Status.maxTotalSize)} in all`);
    if (Status.maxUploads           != null) quotas.push(`at most ${Status.maxUploads} upload(s)`);
    if (Status.maxStationSize       != null) quotas.push(`at most ${sizeOf(Status.maxStationSize)} per station`);
    if (Status.maxUploadsPerStation != null) quotas.push(`at most ${Status.maxUploadsPerStation} per station`);
    if (Status.minFreeSpace         != null) quotas.push(`at least ${sizeOf(Status.minFreeSpace)} free`);
    if (Status.maxUploadsPerMinute  != null) quotas.push(`at most ${Status.maxUploadsPerMinute}/min`);
    if (Status.retentionDays        != null) quotas.push(`kept for ${Status.retentionDays} day(s)`);

    return quotas;

}
