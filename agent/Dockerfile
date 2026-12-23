# syntax=docker/dockerfile:1
# docker build -t ringpine-agent agent
FROM --platform=$BUILDPLATFORM golang:1.27-alpine AS build
WORKDIR /src
COPY go.mod go.sum ./
RUN go mod download
COPY *.go ./
ARG TARGETOS TARGETARCH VERSION=dev
# timetzdata: the final image has no time zone files, and the setting TZ needs them
RUN CGO_ENABLED=0 GOOS=$TARGETOS GOARCH=$TARGETARCH go build -trimpath -tags timetzdata -ldflags "-s -w -X main.version=$VERSION" -o /out/ringpine-agent . && mkdir -p /out/data

FROM scratch
COPY --from=build /etc/ssl/certs/ca-certificates.crt /etc/ssl/certs/
COPY --from=build /out/ringpine-agent /ringpine-agent
# Everyone may write here, so that the agent also works with "user:" set to an ordinary user
COPY --from=build --chmod=1777 /out/data /var/lib/ringpine-agent
# The agent never reads the output of a container with this label: that would be a loop
LABEL io.ringpine.agent=true
VOLUME /var/lib/ringpine-agent
ENTRYPOINT ["/ringpine-agent"]
CMD ["run"]
