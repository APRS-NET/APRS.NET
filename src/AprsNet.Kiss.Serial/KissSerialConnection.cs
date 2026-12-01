using System.IO.Ports;

namespace AprsNet.Kiss;

/// <summary>
/// A lasting connection to a KISS TNC on a serial port, such as a USB TNC (the MFJ TNC-X or the NinoTNC) or a
/// Bluetooth serial link. It opens the port when a read starts and, as <see cref="KissConnection"/> describes, opens it
/// again when it fails or goes away, so unplugging the TNC and plugging it back in only pauses the reads.
/// </summary>
/// <remarks>
/// The port is opened at 8 data bits, no parity, one stop bit and no handshaking, as KISS TNCs expect, with DTR and RTS
/// raised unless <see cref="KissSerialOptions.DtrEnable"/> or <see cref="KissSerialOptions.RtsEnable"/> says otherwise. A USB TNC that
/// comes back under another name (<c>/dev/ttyUSB1</c> instead of <c>/dev/ttyUSB0</c>) isn't found; on Linux, name it
/// by its stable link under <c>/dev/serial/by-id/</c>.
/// </remarks>
public sealed class KissSerialConnection : KissConnection
{
    /// <summary>
    /// Creates a connection to the TNC on <paramref name="portName"/> with the other settings at their defaults;
    /// nothing opens until a read starts.
    /// </summary>
    /// <exception cref="ArgumentException">The port name is empty or the baud rate is not positive.</exception>
    public KissSerialConnection(string portName, int baudRate = KissSerialOptions.DefaultBaudRate)
        : this(new KissSerialOptions { PortName = portName, BaudRate = baudRate }) { }

    /// <summary>Creates a connection with <paramref name="options"/>; nothing opens until a read starts.</summary>
    /// <exception cref="ArgumentException">A setting in <paramref name="options"/> is unusable.</exception>
    public KissSerialConnection(KissSerialOptions options)
        : this(OpenSerial(Validated(options)), options) { }

    internal KissSerialConnection(Func<CancellationToken, Task<Stream>> open, KissSerialOptions options)
        : this(open, options, new SetupTrace()) { }

    private KissSerialConnection(
        Func<CancellationToken, Task<Stream>> open,
        KissSerialOptions options,
        SetupTrace setupTrace
    )
        : base(
            WithSetup(open, Validated(options).Setup, options.TimeProvider, setupTrace),
            Validated(options).PortName,
            options.TncPort,
            options.ReconnectDelay,
            options.MaxReconnectDelay,
            options.TimeProvider,
            options.CreateTransmitLimit(),
            options.QuietWarning,
            reopenWhenSendingText: options.Setup is not null,
            textMode: options.TextMode,
            gpsTimeout: options.GpsTimeout,
            allPorts: options.AllPorts
        )
    {
        PortName = options.PortName;
        setupTrace.Connection = this;
    }

    /// <summary>The serial port the TNC is on.</summary>
    public string PortName { get; }

    /// <summary>
    /// The serial ports present now, sorted, for a settings picker: <c>COM</c> ports on Windows, and <c>/dev/tty*</c>
    /// serial devices on Linux and macOS, including those of plugged-in USB TNCs.
    /// </summary>
    public static IReadOnlyList<string> GetPortNames() =>
        SerialPort.GetPortNames().Distinct().Order(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Opens the port in <paramref name="options"/> as a console on the TNC's command line, with its speed and DTR and
    /// RTS settings; <see cref="KissSerialOptions.Setup"/> isn't run. For setting up a TNC by hand. The port is the
    /// console's alone until it is disposed.
    /// </summary>
    /// <exception cref="ArgumentException">A setting in <paramref name="options"/> is unusable.</exception>
    /// <exception cref="IOException">The port can't be opened, or isn't there.</exception>
    /// <exception cref="UnauthorizedAccessException">The port is held by another program, or may not be opened.</exception>
    public static TncTerminal OpenTerminal(KissSerialOptions options)
    {
        Validated(options);
        return new TncTerminal(OpenPort(options.PortName, options.BaudRate, options.DtrEnable, options.RtsEnable));
    }

    private static KissSerialOptions Validated(KissSerialOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return options;
    }

    private static Func<CancellationToken, Task<Stream>> OpenSerial(KissSerialOptions options)
    {
        var (portName, baudRate, dtr, rts) = (options.PortName, options.BaudRate, options.DtrEnable, options.RtsEnable);
        return token =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(OpenPort(portName, baudRate, dtr, rts));
        };
    }

    /// <summary>
    /// Wraps <paramref name="open"/> so each port it opens is switched into KISS by <paramref name="setup"/> first, and
    /// told to leave KISS when it closes.
    /// </summary>
    private static Func<CancellationToken, Task<Stream>> WithSetup(
        Func<CancellationToken, Task<Stream>> open,
        TncSetup? setup,
        TimeProvider timeProvider,
        SetupTrace setupTrace
    ) =>
        setup is null
            ? open
            : async token =>
            {
                var stream = await open(token).ConfigureAwait(false);
                await EnterKissAsync(stream, setup, timeProvider, token, setupTrace.Callback).ConfigureAwait(false);
                return stream;
            };

    /// <summary>
    /// Runs <paramref name="setup"/>'s enter script on a port just opened, and has the port send its leave script
    /// when it closes. On failure the port is closed and an <see cref="IOException"/> says why, with the setup's hint.
    /// The CLI's one-shot serial link uses this too.
    /// </summary>
    internal static async Task EnterKissAsync(
        Stream stream,
        TncSetup setup,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        Action<TncScriptStep, KissTrafficKind, ReadOnlyMemory<byte>>? trace = null
    )
    {
        try
        {
            await setup.EnterKiss.RunAsync(stream, timeProvider, trace, cancellationToken).ConfigureAwait(false);
        }
        catch (TncScriptException e)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new IOException(
                $"The TNC didn't switch to KISS mode ({setup.Name}): {e.Message}"
                    + (setup.Hint is { } hint ? " " + hint : ""),
                e
            );
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (stream is ISaysGoodbye polite && setup.LeaveKiss is { } leave)
        {
            polite.Goodbye = leave.SentBytes();
        }
    }

    /// <summary>
    /// Takes a setup script's steps to the connection's <see cref="KissConnection.Traffic"/>. The script runs inside
    /// the open delegate, which is made before the connection exists, so the connection is filled in afterwards.
    /// </summary>
    private sealed class SetupTrace
    {
        public KissSerialConnection? Connection { get; set; }

        public Action<TncScriptStep, KissTrafficKind, ReadOnlyMemory<byte>>? Callback =>
            Connection is { IsTracing: true } connection ? connection.TraceSetup : null;
    }

    private void TraceSetup(TncScriptStep step, KissTrafficKind kind, ReadOnlyMemory<byte> bytes) =>
        RaiseTraffic(
            new KissTrafficEventArgs(Clock.GetUtcNow(), kind, bytes.ToArray())
            {
                SetupStep = step,
                EndsLine = !bytes.IsEmpty && bytes.Span[^1] is (byte)'\r' or (byte)'\n',
            }
        );

    /// <summary>
    /// Opens a serial port at 8N1 with no handshaking, as a stream that reports the device going away as an
    /// <see cref="IOException"/>. The CLI's one-shot serial link and its GPS reader open ports this way too; the messages
    /// name <c>device</c>, what is on the port: <c>TNC</c>, or <c>GPS</c> for a GPS receiver.
    /// </summary>
    /// <exception cref="IOException">The port can't be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">The port is held by another program, or may not be opened.</exception>
    internal static Stream OpenPort(
        string portName,
        int baudRate,
        bool dtr = true,
        bool rts = true,
        string device = "TNC"
    )
    {
        var port = CreatePort(portName, baudRate, dtr, rts);
        try
        {
            port.Open();
            return new SerialPortStream(port.BaseStream, port, device) { Discard = port.DiscardInBuffer };
        }
        catch (ArgumentException e)
        {
            // Windows refuses a name that isn't a COM port this way; treat it like any port that can't be opened.
            port.Dispose();
            throw new IOException($"Cannot open the serial port {portName}: {e.Message}", e);
        }
        catch (UnauthorizedAccessException e) when (portName.StartsWith('/') && !File.Exists(portName))
        {
            // .NET on Linux reports a device that isn't there as access denied.
            port.Dispose();
            throw new IOException($"The serial port {portName} is not present; is the {device} plugged in?", e);
        }
        catch
        {
            port.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The port as <see cref="OpenPort"/> opens it. DTR and RTS are raised by default, as a terminal program leaves
    /// them: some radios (the Kenwood TH-D72A among them) hold their output while RTS is low. Boards that use the lines
    /// to reset, such as ESP32 TNCs, need them left low.
    /// </summary>
    internal static SerialPort CreatePort(string portName, int baudRate, bool dtr, bool rts) =>
        new(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = dtr,
            RtsEnable = rts,
        };

    /// <summary>
    /// A serial port's stream that closes the port with it. A serial read does not always notice cancellation, so
    /// cancelling a read closes the port. When the device goes away, .NET closes the port itself and the next read or
    /// write throws <see cref="ObjectDisposedException"/> ("The port is closed") or
    /// <see cref="InvalidOperationException"/>; those become an <see cref="IOException"/>, a lost link to reconnect.
    /// </summary>
    internal sealed class SerialPortStream(Stream stream, IDisposable port, string device = "TNC")
        : Stream,
            ISaysGoodbye,
            IDiscardsInput
    {
        /// <summary>Throws away the driver's receive buffer: <c>SerialPort.DiscardInBuffer</c>.</summary>
        public Action? Discard { get; init; }

        /// <inheritdoc />
        public void DiscardInput()
        {
            try
            {
                Discard?.Invoke();
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                throw Lost(e);
            }
        }

        private readonly Stream _stream = stream;
        private readonly Lock _closing = new();
        private bool _closed;
        private byte[]? _goodbye;

        /// <summary>Bytes written just before the port closes, however it closes, such as the KISS exit frame.</summary>
        public ReadOnlyMemory<byte> Goodbye
        {
            set => Volatile.Write(ref _goodbye, value.IsEmpty ? null : value.ToArray());
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _stream.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _stream.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return _stream.Read(buffer, offset, count);
            }
            catch (Exception e) when (IsClosedPort(e))
            {
                throw Lost(e);
            }
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            await using var closing = cancellationToken.Register(ClosePort).ConfigureAwait(false);
            try
            {
                return await _stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (cancellationToken.IsCancellationRequested)
            {
                // The read can see the cancellation before the registration above runs, and leaving this block
                // then unregisters it: close here too, or the goodbye is never sent.
                ClosePort();
                if (e is OperationCanceledException)
                {
                    throw;
                }

                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception e) when (IsClosedPort(e))
            {
                throw Lost(e);
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            try
            {
                _stream.Write(buffer, offset, count);
            }
            catch (Exception e) when (IsClosedPort(e))
            {
                throw Lost(e);
            }
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            try
            {
                await _stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested && IsClosedPort(e))
            {
                throw Lost(e);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ClosePort();
            }

            base.Dispose(disposing);
        }

        /// <summary>
        /// Says goodbye if there is anything to say, best effort, then closes the port. Only the first call does
        /// it; a concurrent one (a cancelled read and its token's callback) waits for it, so the port never
        /// closes under a goodbye still being written.
        /// </summary>
        private void ClosePort()
        {
            lock (_closing)
            {
                if (_closed)
                {
                    return;
                }

                _closed = true;
                if (Interlocked.Exchange(ref _goodbye, null) is { } goodbye)
                {
                    try
                    {
                        _stream.Write(goodbye, 0, goodbye.Length);
                        _stream.Flush();
                    }
                    catch (Exception e)
                        when (e
                                is IOException
                                    or InvalidOperationException
                                    or ObjectDisposedException
                                    or TimeoutException
                        )
                    {
                        // The port is already gone, such as a TNC that was unplugged: there is no one to say it to.
                    }
                }

                port.Dispose();
            }
        }

        private static bool IsClosedPort(Exception e) => e is ObjectDisposedException or InvalidOperationException;

        // The cause stays as the inner exception: callers already put this message in brackets.
        private IOException Lost(Exception e) =>
            new($"The serial port closed; the {device} was probably unplugged.", e);
    }
}

/// <summary>A port that can send some bytes just before it closes, however it closes.</summary>
internal interface ISaysGoodbye
{
    /// <summary>The bytes to send; empty for none.</summary>
    ReadOnlyMemory<byte> Goodbye { set; }
}
