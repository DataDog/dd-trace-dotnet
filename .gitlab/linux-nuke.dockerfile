ARG BASE_IMAGE=scratch
FROM ${BASE_IMAGE}

# COPY must not retain sources that were deleted since the image was published.
RUN rm -rf /build
COPY *.csproj *.props *.targets /build/
RUN dotnet restore /build
COPY . /build
RUN dotnet build /build --no-restore
WORKDIR /project
