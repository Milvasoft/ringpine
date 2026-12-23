# frozen_string_literal: true

require "json"
require "logger"
require "net/http"
require "openssl"
require "securerandom"
require "socket"
require "time"
require "uri"
require "zlib"

# Sends log lines in the background. Rules: sdks/SPEC.md
module RingpineClient
  PREFIX = "RINGPINE"

  class Sender
    BATCH = 500
    MAX_BYTES = 1_000_000
    attr_reader :dropped

    def initialize(url, key, service: nil, env: nil, version: nil, commit: nil, queue_limit: 10_000, period: 2.0, close_timeout: 5.0)
      raise ArgumentError, "url is required" if url.to_s.empty?
      @uri = URI(url.to_s.sub(%r{/+\z}, "") + "/ingest")
      @key, @limit, @period, @close_timeout = key.to_s, queue_limit, period, close_timeout
      @common = { service: service || File.basename($PROGRAM_NAME.to_s), env: env || ENV["#{PREFIX}_ENV"] || ENV["RAILS_ENV"] || ENV["RACK_ENV"], version: version || ENV["#{PREFIX}_VERSION"], commit: commit || ENV["#{PREFIX}_COMMIT"], host: Socket.gethostname }.reject { |_, v| v.to_s.empty? }
      reset
      at_exit { close }
    end

    # front: our own note about lost lines; it must fit even when the queue is full
    def send_event(event, front: false)
      line = JSON.generate(@common.merge(event).transform_values { |v| plain(v) }) << "\n"
      reset if @pid != Process.pid # threads do not survive a fork; the parent sends what it had queued
      @lock.synchronize do
        return if @closed
        if @queue.size >= @limit && !front
          @dropped += 1
          return
        end
        front ? @queue.unshift(line) : @queue << line
        @thread = Thread.new { run }.tap { |t| t.name = "log-sender" } unless @thread&.alive?
        @cond.broadcast if @queue.size == 1 || @queue.size >= BATCH
      end
    rescue JSON::GeneratorError, Encoding::UndefinedConversionError
      @lock.synchronize { @dropped += 1 }
    end

    def flush(timeout = @close_timeout)
      wait_until(timeout) { @hurry = true; @queue.empty? && !@busy }
    ensure
      @lock.synchronize { @hurry = false }
    end

    def close
      return if @closed || @pid != Process.pid
      @lock.synchronize { @closed = true; @cond.broadcast }
      if @thread && !@thread.join(@close_timeout)
        @lock.synchronize { @abort = true; @cond.broadcast }
        @thread.join(1)
      end
      # Lines that nobody will see in the UI, not even as a number.
      lost = @lock.synchronize do
        @dropped += @queue.size
        @queue.clear
        @dropped - @reported + @pending
      end
      say("#{lost} log lines were not delivered before the application closed") if lost.positive?
    end

    private

    def reset
      @pid, @queue, @lock, @cond, @thread = Process.pid, [], Mutex.new, ConditionVariable.new, nil
      @closed = @abort = @busy = @hurry = @complained = false
      @dropped = @reported = 0
      @pending = 0 # taken from the queue, no answer yet
    end

    def now = Process.clock_gettime(Process::CLOCK_MONOTONIC)

    def wait_until(timeout)
      stop = now + timeout
      @lock.synchronize do
        until yield
          return false if now >= stop
          @cond.broadcast
          @cond.wait(@lock, 0.02)
        end
      end
      true
    end

    def run
      loop do
        lines = @lock.synchronize do
          @cond.wait(@lock, 1) while @queue.empty? && !@closed
          return if @queue.empty?
          stop = now + @period
          @cond.wait(@lock, stop - now) while !@closed && !@hurry && @queue.size < BATCH && now < stop
          n = size = 0
          while n < @queue.size && n < BATCH && size < MAX_BYTES
            size += @queue[n].bytesize
            n += 1
          end
          @busy = true
          @pending = n
          @queue.shift(n)
        end
        deliver(lines)
        @lock.synchronize { @busy = false; @cond.broadcast }
        return if @abort
        lost = @dropped - @reported
        next unless lost.positive? && !@closed && !@complained
        @reported = @dropped
        send_event({ "@t": Time.now.utc.iso8601(6), "@l": "warn", "@m": "#{lost} log lines were dropped before they could be sent", Dropped: lost, logger: PREFIX.downcase }, front: true)
      end
    end

    def deliver(lines)
      body = Zlib.gzip(lines.join, level: 1)
      id = SecureRandom.hex(16) # the server drops a second copy of the same batch
      wait = 0.5
      until @abort
        after = 0
        begin
          r = Net::HTTP.start(@uri.host, @uri.port, use_ssl: @uri.scheme == "https", open_timeout: 10, read_timeout: 30) { |h| h.post(@uri.path, body, "Content-Type" => "application/vnd.serilog.clef", "Content-Encoding" => "gzip", "X-Api-Key" => @key, "X-Batch-Id" => id) }
          code = r.code.to_i
          if code < 300
            settle(lines.size)
            @complained = false
            return
          elsif code == 413 && lines.size > 1
            lines.each_slice((lines.size / 2.0).ceil) { |half| deliver(half) }
            return
          elsif code.between?(400, 499) && ![408, 429].include?(code)
            settle(lines.size, lost: true)
            complain("the server refused #{lines.size} log lines: #{code} #{r.body}")
            return
          end
          after = r["Retry-After"].to_f
          complain("server answered #{code}; will keep trying")
        rescue SystemCallError, SocketError, IOError, Timeout::Error, OpenSSL::SSL::SSLError => e
          complain("cannot reach #{@uri}: #{e.message}; will keep trying")
        end
        pause = after.positive? ? after : wait
        before = @closed
        stop = now + (before ? [pause, 0.5].min : pause)
        @lock.synchronize { @cond.wait(@lock, stop - now) while now < stop && !@abort && @closed == before }
        wait = [wait * 2, 30.0].min
      end
      settle(lines.size, lost: true)
    end

    def settle(count, lost: false)
      @lock.synchronize do
        @pending -= count
        @dropped += count if lost
      end
    end

    def complain(text)
      return if @complained
      @complained = true
      say(text)
    end

    def say(text) = warn("[#{PREFIX.downcase}] #{text}")

    def plain(v)
      case v
      when String then v.encode("UTF-8", invalid: :replace, undef: :replace).scrub
      when Numeric, true, false, nil then v.is_a?(Float) && !v.finite? ? v.to_s : v
      when Symbol then v.to_s
      when Time then v.utc.iso8601(6)
      when Hash then v.transform_values { |x| plain(x) }
      when Array then v.map { |x| plain(x) }
      else v.to_s
      end
    end
  end

  # Drop-in ::Logger: level, progname, tagged logging and blocks work as usual.
  class Logger < ::Logger
    LEVELS = %w[debug info warn error fatal info].freeze

    def initialize(url, key, level: ::Logger::DEBUG, progname: nil, **options)
      super(nil, level: level, progname: progname)
      @sender = Sender.new(url, key, **options)
    end

    { debug: 0, info: 1, warn: 2, error: 3, fatal: 4, unknown: 5 }.each do |name, severity|
      define_method(name) { |message = nil, exception: nil, **attributes, &block| write(severity, message, exception, attributes, &block) }
    end

    def add(severity, message = nil, progname = nil, &block)
      write(severity || UNKNOWN, message.nil? && !block ? progname : message, nil, {}, progname, &block)
    end
    alias log add

    def dropped = @sender.dropped
    def flush(timeout = 5.0) = @sender.flush(timeout)
    def close = @sender.close

    private

    def write(severity, message, exception, attributes, program = nil, &block)
      return true if severity < level
      message = block.call if message.nil? && block
      exception ||= message if message.is_a?(Exception)
      text = message.is_a?(Exception) ? message.message : message.to_s
      event = { "@t": Time.now.utc.iso8601(6), "@l": LEVELS[severity] || "info", "@m": text.gsub(/\{(\w+)\}/) { attributes.key?($1.to_sym) ? attributes[$1.to_sym].to_s : $& } }
      event[:"@mt"] = text if text.include?("{") && !attributes.empty?
      event[:"@x"] = trace(exception) if exception
      name = program || progname
      event[:logger] = name if name && !name.equal?(message)
      event.merge!(span, attributes)
      @sender.send_event(event)
      true
    end

    def trace(e)
      parts = []
      8.times { break unless e; parts << "#{e.class}: #{e.message}\n#{(e.backtrace || []).map { |l| "\tfrom #{l}" }.join("\n")}"; e = e.cause }
      parts.join("\nCaused by: ")
    end

    def span
      return {} unless defined?(::OpenTelemetry::Trace)
      c = ::OpenTelemetry::Trace.current_span.context
      c.valid? ? { "@tr": c.hex_trace_id, "@sp": c.hex_span_id } : {}
    end
  end
end
